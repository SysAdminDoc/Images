using System.IO;
using System.Text.RegularExpressions;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

/// <summary>The kinds of picture that get an album of their own. Stored in the catalog as text.</summary>
public static class ContentKinds
{
    public const string Screenshot = "screenshot";
    public const string Receipt = "receipt";
    public const string Document = "document";

    public static string Label(string kind) => kind switch
    {
        Screenshot => Strings.SmartRuleKindScreenshots,
        Receipt => Strings.SmartRuleKindReceipts,
        Document => Strings.SmartRuleKindDocuments,
        _ => kind
    };
}

/// <summary>What OCR found in a picture: words, lines, and lines that end in a price.</summary>
public sealed record OcrTextStats(int Words, int Lines, int PriceLines);

/// <summary>A file's kind in the catalog. Cleared means someone said the guess was wrong.</summary>
public readonly record struct CatalogContentKindState(string? Kind, bool Cleared);

/// <summary>
/// Sorts screenshots, receipts and documents out of the photos (V40-41). Screenshots go by name
/// or by a screen-sized PNG with no camera data; receipts and documents need paper-colored
/// pictures whose OCR text is dense enough, so OCR runs only on those.
/// </summary>
public static partial class ContentKindClassifier
{
    private const int MaxOcrEdge = 2400;

    // Width x height of common monitors, laptops and phones, either way up.
    private static readonly HashSet<(int, int)> ScreenSizes =
    [
        (1280, 720), (1280, 800), (1280, 1024), (1366, 768), (1440, 900), (1536, 864), (1600, 900),
        (1680, 1050), (1920, 1080), (1920, 1200), (2048, 1152), (2560, 1080), (2560, 1440), (2560, 1600),
        (2880, 1800), (3024, 1964), (3440, 1440), (3456, 2234), (3840, 1600), (3840, 2160), (5120, 1440),
        (750, 1334), (828, 1792), (1080, 1920), (1080, 2220), (1080, 2280), (1080, 2340), (1080, 2400),
        (1125, 2436), (1170, 2532), (1179, 2556), (1242, 2688), (1284, 2778), (1290, 2796), (1440, 2560),
        (1440, 3040), (1440, 3088), (1440, 3120), (1440, 3200)
    ];

    public static IReadOnlyList<SmartCollectionDefinition> BuiltInCollections() =>
    [
        new(Strings.SmartRuleKindScreenshots, new SmartCollectionCriteria(ContentKind: ContentKinds.Screenshot)),
        new(Strings.SmartRuleKindReceipts, new SmartCollectionCriteria(ContentKind: ContentKinds.Receipt)),
        new(Strings.SmartRuleKindDocuments, new SmartCollectionCriteria(ContentKind: ContentKinds.Document))
    ];

    public static bool LooksLikeScreenshotName(string fileName) => ScreenshotName().IsMatch(fileName);

    public static bool IsScreenSize(int width, int height)
        => ScreenSizes.Contains((width, height)) || ScreenSizes.Contains((height, width));

    /// <param name="palette">The catalog's dominant color name; paper reads as "light" or "gray".</param>
    /// <param name="readText">Runs OCR. Only called for paper-colored pictures; null skips it.</param>
    public static string? Classify(
        string path,
        int width,
        int height,
        string format,
        bool hasCameraData,
        string? palette,
        Func<OcrTextStats?>? readText)
    {
        if (!hasCameraData &&
            (LooksLikeScreenshotName(Path.GetFileName(path)) ||
             (string.Equals(format, "PNG", StringComparison.OrdinalIgnoreCase) && IsScreenSize(width, height))))
        {
            return ContentKinds.Screenshot;
        }

        if (readText is null || width <= 0 || height <= 0 || palette is not ("light" or "gray"))
            return null;

        if (readText() is not { } text)
            return null;

        var tall = Math.Max(width, height) >= 1.8 * Math.Min(width, height);
        if (text.PriceLines >= 4 || (tall && text.Lines >= 4 && (text.PriceLines >= 2 || text.Words >= 15)))
            return ContentKinds.Receipt;

        // A page: plenty of words in plenty of lines, on a page-shaped or photo-shaped picture.
        return text.Words >= 40 && text.Lines >= 6 && !tall ? ContentKinds.Document : null;
    }

    public static OcrTextStats Count(IReadOnlyList<string> lines)
    {
        var words = 0;
        var prices = 0;
        foreach (var line in lines)
        {
            words += line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            if (PriceAtEnd().IsMatch(line))
                prices++;
        }

        return new OcrTextStats(words, lines.Count, prices);
    }

    /// <summary>Windows OCR on a copy scaled to fit its size limit; null when OCR can't run.</summary>
    public static OcrTextStats? ReadTextStats(string path)
    {
        try
        {
            var ocr = new OcrService();
            if (!ocr.IsAvailable())
                return null;

            using var image = MagickSafeReader.Read(path);
            image.AutoOrient();
            if (Math.Max(image.Width, image.Height) > MaxOcrEdge)
                image.Resize(new MagickGeometry(MaxOcrEdge, MaxOcrEdge));
            image.Format = MagickFormat.Png;
            using var stream = new MemoryStream(image.ToByteArray());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var result = ocr.ExtractTextAsync(stream, timeout.Token).GetAwaiter().GetResult();
            return result is null ? null : Count(result.Lines.Select(line => line.Text).ToList());
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException or NotSupportedException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^(screenshot|screen shot|screen_shot|scrnshot|capture d.\s?[ée]cran|bildschirmfoto)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ScreenshotName();

    [GeneratedRegex(@"\d+[.,]\d{2}\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex PriceAtEnd();
}
