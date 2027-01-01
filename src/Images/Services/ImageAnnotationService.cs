using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ImageMagick;
using ImageMagick.Drawing;
using Images.Localization;

namespace Images.Services;

public enum ImageAnnotationKind
{
    Arrow,
    Text,
    Rectangle,
    Ellipse,
    Number,
    Freehand,
    Blur,
    Pixelate,
    Redact
}

public sealed record ImageAnnotationPoint(double X, double Y);

public sealed record ImageAnnotationItem(
    ImageAnnotationKind Kind,
    double X,
    double Y,
    double Width,
    double Height,
    double EndX,
    double EndY,
    string Text,
    int Number,
    string Color,
    double StrokeWidth,
    double FontSize,
    IReadOnlyList<ImageAnnotationPoint> Points);

public sealed record ImageAnnotationPlan(IReadOnlyList<ImageAnnotationItem> Items)
{
    public static ImageAnnotationPlan Empty { get; } = new([]);

    /// <summary>
    /// V140-267: the side of the compression block a Redact box grows to, read from the source
    /// when the annotations were made: 8, or 16 and up for a chroma-subsampled JPEG.
    /// </summary>
    public int RedactBlockSize { get; init; } = ImageAnnotationService.DefaultRedactBlockSize;

    public bool IsEmpty => Items.Count == 0;

    public bool HasRedaction => Items.Any(item => item.Kind == ImageAnnotationKind.Redact);

    public string Label => IsEmpty
        ? Strings.NoAnnotationLabel
        : Strings.Format("AnnotationLabelFormat", Items.Count);

    public IReadOnlyDictionary<string, string> ToEditParameters()
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["items"] = JsonSerializer.Serialize(Items, ImageAnnotationService.JsonOptions)
        };
        if (HasRedaction && RedactBlockSize != ImageAnnotationService.DefaultRedactBlockSize)
            parameters["redactBlock"] = RedactBlockSize.ToString(CultureInfo.InvariantCulture);
        return parameters;
    }
}

public static class ImageAnnotationService
{
    public const int DefaultRedactBlockSize = 8;
    private const int MaxRedactBlockSize = 32;

    /// <summary>More annotations than anyone draws. A saved edit with more is refused, not replayed.</summary>
    public const int MaxItems = 10_000;

    /// <summary>More pen points, over all annotations, than anyone draws with a point every 2 pixels.</summary>
    public const int MaxPoints = 100_000;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static ImageAnnotationPlan FromParameters(IReadOnlyDictionary<string, string> parameters)
    {
        if (!parameters.TryGetValue("items", out var json) || string.IsNullOrWhiteSpace(json))
            return ImageAnnotationPlan.Empty;

        try
        {
            var items = JsonSerializer.Deserialize<List<ImageAnnotationItem>>(json, JsonOptions) ?? [];
            CheckLimits(items);
            var block = parameters.TryGetValue("redactBlock", out var text) &&
                int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : DefaultRedactBlockSize;
            return Normalize(new ImageAnnotationPlan(items) { RedactBlockSize = block });
        }
        catch (JsonException)
        {
            return ImageAnnotationPlan.Empty;
        }
    }

    private static void CheckLimits(List<ImageAnnotationItem> items)
    {
        if (items.Count > MaxItems)
        {
            throw new EditStackLimitException(Strings.Format(
                nameof(Strings.EditStackTooManyAnnotationsFormat),
                items.Count.ToString("N0", CultureInfo.CurrentCulture),
                MaxItems.ToString("N0", CultureInfo.CurrentCulture)));
        }

        var points = items.Sum(item => (long)(item?.Points?.Count ?? 0));
        if (points > MaxPoints)
        {
            throw new EditStackLimitException(Strings.Format(
                nameof(Strings.EditStackTooManyAnnotationPointsFormat),
                points.ToString("N0", CultureInfo.CurrentCulture),
                MaxPoints.ToString("N0", CultureInfo.CurrentCulture)));
        }
    }

    public static ImageAnnotationPlan Normalize(ImageAnnotationPlan plan)
    {
        var items = plan.Items
            .Where(item => IsRenderable(item))
            .Select(NormalizeItem)
            .ToList();
        return new ImageAnnotationPlan(items) { RedactBlockSize = NormalizeBlockSize(plan.RedactBlockSize) };
    }

    public static void Apply(MagickImage image, ImageAnnotationPlan plan) => Apply(image, plan, sourceGrid: null);

    /// <param name="sourceGrid">Where the edits before this one (crop, turn, flip, resize) moved the
    /// points of the source picture, so Redact blocks are counted from the source's corner. Null when
    /// <paramref name="image"/> is the source as read.</param>
    internal static void Apply(MagickImage image, ImageAnnotationPlan plan, RegionMap? sourceGrid)
    {
        ArgumentNullException.ThrowIfNull(image);
        var normalized = Normalize(plan);
        if (normalized.IsEmpty)
            return;

        // A picture read straight from a subsampled JPEG says so itself, whatever the plan recorded.
        var redactBlock = Math.Max(normalized.RedactBlockSize, RedactBlockSizeOf(image));
        foreach (var item in normalized.Items)
        {
            switch (item.Kind)
            {
                case ImageAnnotationKind.Rectangle:
                    DrawRectangle(image, item);
                    break;
                case ImageAnnotationKind.Ellipse:
                    DrawEllipse(image, item);
                    break;
                case ImageAnnotationKind.Arrow:
                    DrawArrow(image, item);
                    break;
                case ImageAnnotationKind.Text:
                    DrawText(image, item);
                    break;
                case ImageAnnotationKind.Number:
                    DrawNumber(image, item);
                    break;
                case ImageAnnotationKind.Freehand:
                    DrawFreehand(image, item);
                    break;
                case ImageAnnotationKind.Blur:
                    ApplyBlur(image, item);
                    break;
                case ImageAnnotationKind.Pixelate:
                    ApplyPixelate(image, item);
                    break;
                case ImageAnnotationKind.Redact:
                    ApplyRedaction(image, item, redactBlock, sourceGrid);
                    break;
            }
        }
    }

    /// <summary>
    /// V140-319: annotations are stored on the unedited picture, so the edits before them in the stack
    /// (crop, turn, flip, resize, straighten, perspective) move them onto the edited picture. Points
    /// follow the map, a box becomes the box around its moved corners, and stroke widths and type sizes
    /// grow or shrink with the picture. Text and numbers stay level.
    /// </summary>
    internal static ImageAnnotationPlan MapToEdited(ImageAnnotationPlan plan, RegionMap map)
    {
        var scale = map.Scale;
        return plan with { Items = plan.Items.Select(item => Move(item, map.ToEdited, scale)).ToList() };
    }

    /// <summary>
    /// V140-376: the way back. The Annotations window draws on the edited picture, and the items it
    /// keeps go on the unedited one, so <see cref="MapToEdited"/> puts them where they were drawn. A box
    /// through a crop, turn or flip comes back the same size; through a straighten or a perspective fix
    /// it can only grow, which still covers what a Redact box was drawn over.
    /// </summary>
    internal static IReadOnlyList<ImageAnnotationItem> MapToSource(IEnumerable<ImageAnnotationItem> items, RegionMap map)
    {
        var scale = map.Scale is > 0 and var s ? 1 / s : 1;
        return items.Select(item => Move(item, map.ToSource, scale)).ToList();
    }

    private static ImageAnnotationItem Move(ImageAnnotationItem item, Func<double, double, (double X, double Y)> move, double scale)
    {
        var (x1, y1, x2, y2) = Rect(item);
        var box = Bounds(x1, y1, x2, y2, move);
        var isBox = item.Kind is ImageAnnotationKind.Rectangle or ImageAnnotationKind.Ellipse or
            ImageAnnotationKind.Blur or ImageAnnotationKind.Pixelate or ImageAnnotationKind.Redact;
        var (x, y) = isBox ? (box.Left, box.Top) : move(item.X, item.Y);
        var (endX, endY) = move(item.EndX, item.EndY);
        return item with
        {
            X = x,
            Y = y,
            Width = isBox ? box.Right - box.Left : item.Width,
            Height = isBox ? box.Bottom - box.Top : item.Height,
            EndX = endX,
            EndY = endY,
            StrokeWidth = item.StrokeWidth * scale,
            FontSize = item.FontSize * scale,
            Points = item.Points.Select(point => move(point.X, point.Y)).Select(point => new ImageAnnotationPoint(point.X, point.Y)).ToList()
        };
    }

    public static IReadOnlyDictionary<string, string> ToEditParameters(IEnumerable<ImageAnnotationItem> items)
        => Normalize(new ImageAnnotationPlan(items.ToList())).ToEditParameters();

    /// <summary>True when an enabled annotation edit in <paramref name="operations"/> has a Redact box.</summary>
    public static bool ContainsRedaction(IEnumerable<EditOperation> operations)
        => operations.Any(operation =>
            operation.Enabled &&
            string.Equals(operation.Kind, "annotation", StringComparison.OrdinalIgnoreCase) &&
            FromParameters(operation.Parameters).HasRedaction);

    /// <summary>
    /// V140-267: the area a Redact box covers, grown outward to whole <paramref name="block"/>-pixel
    /// blocks so that no block the source compressed together is left half hidden, and kept inside
    /// the picture. Empty when the box lies outside it.
    /// </summary>
    public static (int X, int Y, int Width, int Height) RedactArea(ImageAnnotationItem item, int block, int imageWidth, int imageHeight)
        => RedactArea(item, block, imageWidth, imageHeight, sourceGrid: null);

    /// <summary>
    /// V140-312: with <paramref name="sourceGrid"/> the blocks are the source picture's, counted from
    /// its corner and carried through the edits before the annotation, so a box after a crop by an
    /// offset that isn't a whole block still covers whole source blocks, a straighten or a perspective
    /// fix included (V140-367). If the grid can't be followed, the blocks are counted from this picture's corner.
    /// V140-318: the corner is the one of the picture as stored, so on a photo turned upright by its
    /// orientation tag the blocks still line up with the file's.
    /// </summary>
    internal static (int X, int Y, int Width, int Height) RedactArea(
        ImageAnnotationItem item, int block, int imageWidth, int imageHeight, RegionMap? sourceGrid)
    {
        block = NormalizeBlockSize(block);
        var (x1, y1, x2, y2) = Rect(item);
        imageWidth = Math.Max(0, imageWidth);
        imageHeight = Math.Max(0, imageHeight);
        (x1, x2) = (Math.Clamp(x1, 0, imageWidth), Math.Clamp(x2, 0, imageWidth));
        (y1, y2) = (Math.Clamp(y1, 0, imageHeight), Math.Clamp(y2, 0, imageHeight));
        if (x2 <= x1 || y2 <= y1)
            return (0, 0, 0, 0);

        var grid = sourceGrid is { CanMap: true } ? sourceGrid : null;
        var source = Bounds(x1, y1, x2, y2, grid is null ? static (x, y) => (x, y) : grid.EditedToStored);
        var edited = Bounds(
            Math.Floor(Snap(source.Left) / block) * block,
            Math.Floor(Snap(source.Top) / block) * block,
            Math.Ceiling(Snap(source.Right) / block) * block,
            Math.Ceiling(Snap(source.Bottom) / block) * block,
            grid is null ? static (x, y) => (x, y) : grid.StoredToEdited);
        var left = Math.Clamp((int)Math.Floor(Snap(edited.Left)), 0, imageWidth);
        var top = Math.Clamp((int)Math.Floor(Snap(edited.Top)), 0, imageHeight);
        var right = Math.Clamp((int)Math.Ceiling(Snap(edited.Right)), left, imageWidth);
        var bottom = Math.Clamp((int)Math.Ceiling(Snap(edited.Bottom)), top, imageHeight);
        return (left, top, right - left, bottom - top);
    }

    // The bounds of a rectangle's four corners once moved; a turn by other than a right angle tilts it.
    private static (double Left, double Top, double Right, double Bottom) Bounds(
        double x1, double y1, double x2, double y2, Func<double, double, (double X, double Y)> move)
    {
        var corners = new[] { move(x1, y1), move(x2, y1), move(x1, y2), move(x2, y2) };
        return (corners.Min(p => p.X), corners.Min(p => p.Y), corners.Max(p => p.X), corners.Max(p => p.Y));
    }

    // A resize leaves rounding noise on edges that are whole pixels; it mustn't grow the area a block.
    private static double Snap(double value)
    {
        var whole = Math.Round(value);
        return Math.Abs(value - whole) < 1e-6 ? whole : value;
    }

    /// <summary>
    /// The block a Redact box on this file grows to: the JPEG's MCU (8 times its largest sampling
    /// factor, so 16 for 4:2:0) for a JPEG, and 8 for anything else.
    /// </summary>
    public static int RedactBlockSizeFor(string path)
    {
        if (!IsJpeg(path))
            return DefaultRedactBlockSize;

        var mcu = JpegMetadataSegments.ReadMcuSize(path);
        return NormalizeBlockSize(Math.Max(mcu.Width, mcu.Height));
    }

    /// <summary>
    /// V140-318: the grid Redact boxes on the file grow to, for a picture of it turned upright:
    /// blocks are counted from the corner of the picture as stored, before its orientation tag.
    /// </summary>
    internal static RegionMap RedactGridFor(string path, int uprightWidth, int uprightHeight)
        => RegionMap.Start(uprightWidth, uprightHeight, StoredOrientationOf(path));

    /// <summary>The orientation tag of the file as stored, or 0 when it has none or can't be read.</summary>
    internal static int StoredOrientationOf(string path)
    {
        try
        {
            using var header = MagickSafeReader.Ping(path);
            return (int)header.Orientation;
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return 0;
        }
    }

    /// <summary>
    /// V140-267: true for a WebP whose picture is stored lossy (a VP8 stream, alone or in an animation
    /// frame). Lossy WebP spreads detail across the whole picture, so covering part of it can leave
    /// traces of the hidden content in the rest.
    /// </summary>
    public static bool IsLossyWebP(string path)
    {
        try
        {
            using var stream = MagickSafeReader.OpenSharedRead(path);
            Span<byte> header = stackalloc byte[12];
            if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length ||
                !header[..4].SequenceEqual("RIFF"u8) || !header[8..12].SequenceEqual("WEBP"u8))
                return false;

            return ContainsLossyChunk(stream, stream.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    // Walks RIFF chunks up to end; an ANMF frame holds its own chunks after a 16-byte frame header.
    private static bool ContainsLossyChunk(Stream stream, long end)
    {
        Span<byte> chunk = stackalloc byte[8];
        for (var count = 0; count < 4096 && stream.Position + chunk.Length <= end; count++)
        {
            if (stream.ReadAtLeast(chunk, chunk.Length, throwOnEndOfStream: false) < chunk.Length)
                return false;

            var size = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            var next = Math.Min(end, stream.Position + size + (size & 1));
            if (chunk[..4].SequenceEqual("VP8 "u8))
                return true;
            if (chunk[..4].SequenceEqual("ANMF"u8) && size > 16)
            {
                stream.Position += 16;
                if (ContainsLossyChunk(stream, next))
                    return true;
            }

            stream.Position = next;
        }

        return false;
    }

    private static bool IsJpeg(string path)
    {
        try
        {
            using var stream = MagickSafeReader.OpenSharedRead(path);
            Span<byte> start = stackalloc byte[3];
            return stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) == start.Length &&
                start[0] == 0xFF && start[1] == 0xD8 && start[2] == 0xFF;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    // A JPEG read by ImageMagick records its sampling, for example "2x2,1x1,1x1" for 4:2:0.
    private static int RedactBlockSizeOf(MagickImage image)
    {
        if (image.Format is not (MagickFormat.Jpeg or MagickFormat.Jpg or MagickFormat.Pjpeg or MagickFormat.Jpe))
            return DefaultRedactBlockSize;

        var sampling = image.GetAttribute("jpeg:sampling-factor");
        if (string.IsNullOrWhiteSpace(sampling))
            return DefaultRedactBlockSize;

        var largest = 1;
        foreach (var factor in sampling.Split(',')[0].Split('x'))
        {
            if (int.TryParse(factor, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                largest = Math.Max(largest, value);
        }

        return NormalizeBlockSize(largest * DefaultRedactBlockSize);
    }

    private static int NormalizeBlockSize(int block)
        => block <= DefaultRedactBlockSize
            ? DefaultRedactBlockSize
            : Math.Min(MaxRedactBlockSize, (block + DefaultRedactBlockSize - 1) / DefaultRedactBlockSize * DefaultRedactBlockSize);

    private static ImageAnnotationItem NormalizeItem(ImageAnnotationItem item)
    {
        var color = string.IsNullOrWhiteSpace(item.Color) ? "#F38BA8" : item.Color.Trim();
        var stroke = Math.Clamp(double.IsFinite(item.StrokeWidth) ? item.StrokeWidth : 4, 1, 80);
        var font = Math.Clamp(double.IsFinite(item.FontSize) ? item.FontSize : 34, 8, 220);
        var text = item.Text ?? "";
        var points = (item.Points ?? [])
            .Where(point => double.IsFinite(point.X) && double.IsFinite(point.Y))
            .ToList();

        return item with
        {
            X = Finite(item.X),
            Y = Finite(item.Y),
            Width = Math.Max(0, Finite(item.Width)),
            Height = Math.Max(0, Finite(item.Height)),
            EndX = Finite(item.EndX),
            EndY = Finite(item.EndY),
            Text = text,
            Number = Math.Max(1, item.Number),
            Color = color,
            StrokeWidth = stroke,
            FontSize = font,
            Points = points
        };
    }

    private static bool IsRenderable(ImageAnnotationItem item)
        => item.Kind switch
        {
            ImageAnnotationKind.Text => !string.IsNullOrWhiteSpace(item.Text),
            ImageAnnotationKind.Freehand => (item.Points?.Count ?? 0) >= 2,
            ImageAnnotationKind.Arrow => Distance(item.X, item.Y, item.EndX, item.EndY) >= 2,
            ImageAnnotationKind.Number => true,
            _ => item.Width >= 1 && item.Height >= 1
        };

    private static void DrawRectangle(MagickImage image, ImageAnnotationItem item)
    {
        var (x1, y1, x2, y2) = Rect(item);
        new Drawables()
            .FillColor(MagickColors.Transparent)
            .StrokeColor(ParseColor(item.Color))
            .StrokeWidth(item.StrokeWidth)
            .Rectangle(x1, y1, x2, y2)
            .Draw(image);
    }

    private static void DrawEllipse(MagickImage image, ImageAnnotationItem item)
    {
        var (x1, y1, x2, y2) = Rect(item);
        var rx = Math.Max(1, (x2 - x1) / 2);
        var ry = Math.Max(1, (y2 - y1) / 2);
        new Drawables()
            .FillColor(MagickColors.Transparent)
            .StrokeColor(ParseColor(item.Color))
            .StrokeWidth(item.StrokeWidth)
            .Ellipse(x1 + rx, y1 + ry, rx, ry, 0, 360)
            .Draw(image);
    }

    private static void DrawArrow(MagickImage image, ImageAnnotationItem item)
    {
        var color = ParseColor(item.Color);
        var draw = new Drawables()
            .FillColor(MagickColors.Transparent)
            .StrokeColor(color)
            .StrokeWidth(item.StrokeWidth);

        var tangentStartX = item.X;
        var tangentStartY = item.Y;
        if (item.Points.Count >= 4)
        {
            draw.Bezier(item.Points.Take(4).Select(point => new PointD(point.X, point.Y)));
            tangentStartX = item.Points[2].X;
            tangentStartY = item.Points[2].Y;
        }
        else
        {
            draw.Line(item.X, item.Y, item.EndX, item.EndY);
        }

        var angle = Math.Atan2(item.EndY - tangentStartY, item.EndX - tangentStartX);
        var headLength = Math.Max(12, item.StrokeWidth * 4);
        var left = ArrowPoint(item.EndX, item.EndY, angle + Math.PI * 0.82, headLength);
        var right = ArrowPoint(item.EndX, item.EndY, angle - Math.PI * 0.82, headLength);
        draw.Line(item.EndX, item.EndY, left.X, left.Y)
            .Line(item.EndX, item.EndY, right.X, right.Y)
            .Draw(image);
    }

    private static void DrawText(MagickImage image, ImageAnnotationItem item)
    {
        new Drawables()
            .Font("Segoe UI")
            .FontPointSize(item.FontSize)
            .FillColor(ParseColor(item.Color))
            .Text(item.X, item.Y + item.FontSize, item.Text)
            .Draw(image);
    }

    private static void DrawNumber(MagickImage image, ImageAnnotationItem item)
    {
        var radius = Math.Max(12, item.FontSize * 0.55);
        var color = ParseColor(item.Color);
        var label = item.Number.ToString(CultureInfo.InvariantCulture);

        new Drawables()
            .FillColor(color)
            .StrokeColor(color)
            .StrokeWidth(Math.Max(1, item.StrokeWidth))
            .Circle(item.X, item.Y, item.X + radius, item.Y)
            .Draw(image);

        new Drawables()
            .Font("Segoe UI")
            .FontPointSize(radius)
            .FillColor(ContrastingTextColor(color))
            .Text(item.X - radius * 0.35, item.Y + radius * 0.35, label)
            .Draw(image);
    }

    private static void DrawFreehand(MagickImage image, ImageAnnotationItem item)
    {
        new Drawables()
            .FillColor(MagickColors.Transparent)
            .StrokeColor(ParseColor(item.Color))
            .StrokeWidth(item.StrokeWidth)
            .Polyline(item.Points.Select(point => new PointD(point.X, point.Y)))
            .Draw(image);
    }

    private static void ApplyBlur(MagickImage image, ImageAnnotationItem item)
    {
        if (!TryCropRegion(image, item, out var geometry))
            return;

        using var region = image.Clone();
        region.Crop(geometry);
        region.Blur(0, Math.Max(4, Math.Min(28, Math.Min(geometry.Width, geometry.Height) * 0.2)));
        image.Composite(region, geometry.X, geometry.Y, CompositeOperator.Over);
    }

    private static void ApplyPixelate(MagickImage image, ImageAnnotationItem item)
    {
        if (!TryCropRegion(image, item, out var geometry))
            return;

        using var region = image.Clone();
        region.Crop(geometry);
        var smallWidth = Math.Max(1, (int)geometry.Width / 10);
        var smallHeight = Math.Max(1, (int)geometry.Height / 10);
        region.Resize(new MagickGeometry((uint)smallWidth, (uint)smallHeight)
        {
            IgnoreAspectRatio = true
        }, FilterType.Point);
        region.Resize(new MagickGeometry(geometry.Width, geometry.Height)
        {
            IgnoreAspectRatio = true
        }, FilterType.Point);
        image.Composite(region, geometry.X, geometry.Y, CompositeOperator.Over);
    }

    // Opaque black with hard edges: no antialiasing, so every pixel in the area is fully covered.
    private static void ApplyRedaction(MagickImage image, ImageAnnotationItem item, int block, RegionMap? sourceGrid)
    {
        var (x, y, width, height) = RedactArea(item, block, (int)image.Width, (int)image.Height, sourceGrid);
        if (width <= 0 || height <= 0)
            return;

        new Drawables()
            .DisableStrokeAntialias()
            .FillColor(MagickColors.Black)
            .StrokeColor(MagickColors.Transparent)
            .Rectangle(x, y, x + width - 1, y + height - 1)
            .Draw(image);
    }

    private static bool TryCropRegion(MagickImage image, ImageAnnotationItem item, out MagickGeometry geometry)
    {
        var (x1, y1, x2, y2) = Rect(item);
        var left = Math.Clamp((int)Math.Floor(x1), 0, Math.Max(0, (int)image.Width - 1));
        var top = Math.Clamp((int)Math.Floor(y1), 0, Math.Max(0, (int)image.Height - 1));
        var right = Math.Clamp((int)Math.Ceiling(x2), left + 1, (int)image.Width);
        var bottom = Math.Clamp((int)Math.Ceiling(y2), top + 1, (int)image.Height);
        geometry = new MagickGeometry(left, top, (uint)(right - left), (uint)(bottom - top));
        return geometry.Width > 0 && geometry.Height > 0;
    }

    private static (double X1, double Y1, double X2, double Y2) Rect(ImageAnnotationItem item)
    {
        var x1 = Math.Min(item.X, item.X + item.Width);
        var y1 = Math.Min(item.Y, item.Y + item.Height);
        var x2 = Math.Max(item.X, item.X + item.Width);
        var y2 = Math.Max(item.Y, item.Y + item.Height);
        return (x1, y1, x2, y2);
    }

    private static ImageAnnotationPoint ArrowPoint(double x, double y, double angle, double length)
        => new(x + Math.Cos(angle) * length, y + Math.Sin(angle) * length);

    private static IMagickColor<float> ParseColor(string color)
    {
        try
        {
            return new MagickColor(color);
        }
        catch
        {
            return MagickColors.Red;
        }
    }

    private static IMagickColor<float> ContrastingTextColor(IMagickColor<float> background)
    {
        var r = background.R / 257.0;
        var g = background.G / 257.0;
        var b = background.B / 257.0;
        var luminance = 0.299 * r + 0.587 * g + 0.114 * b;
        return luminance > 186 ? MagickColors.Black : MagickColors.White;
    }

    private static double Distance(double x1, double y1, double x2, double y2)
        => Math.Sqrt(Math.Pow(x2 - x1, 2) + Math.Pow(y2 - y1, 2));

    private static double Finite(double value)
        => double.IsFinite(value) ? value : 0;
}
