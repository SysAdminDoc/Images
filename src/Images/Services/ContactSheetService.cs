using System.Globalization;
using System.IO;
using ImageMagick;
using ImageMagick.Drawing;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public sealed record ContactSheetOptions(
    int Columns = 4,
    int ThumbnailWidth = 300,
    int ThumbnailHeight = 225,
    int MarginPx = 20,
    int CaptionHeightPx = 24,
    bool ShowFilename = true,
    bool ShowDimensions = false,
    string? WatermarkText = null,
    MagickColor? BackgroundColor = null,
    MagickColor? TextColor = null,
    MagickColor? PlaceholderColor = null,
    bool ShowDateTaken = false,
    ContactSheetPageOptions? Page = null)
{
    public MagickColor EffectiveBackground => BackgroundColor ?? new MagickColor("#1E1E2E");
    public MagickColor EffectiveText => TextColor ?? new MagickColor("#CDD6F4");
    public MagickColor EffectivePlaceholder => PlaceholderColor ?? new MagickColor("#45475A");
}

public enum ContactSheetPaper
{
    Letter,
    Legal,
    Tabloid,
    A4,
    A3
}

/// <summary>
/// V50-30: the sheet as printable PDF pages instead of one picture. The header and footer fill in
/// <c>{folder}</c>, <c>{date}</c>, <c>{page}</c> and <c>{pages}</c> on each page. V50-31: a print
/// size in inches (a picture package) replaces the grid with as many pictures of that size as fit,
/// turned when that fits more, centered on the page.
/// </summary>
public sealed record ContactSheetPageOptions(
    ContactSheetPaper Paper = ContactSheetPaper.Letter,
    bool Landscape = false,
    double MarginInches = 0.5,
    int Rows = 5,
    string Header = ContactSheetPageOptions.DefaultHeader,
    string Footer = ContactSheetPageOptions.DefaultFooter,
    double PrintWidthInches = 0,
    double PrintHeightInches = 0)
{
    public const string DefaultHeader = "{folder}";
    public const string DefaultFooter = "{date}      {page} / {pages}";

    public bool IsPrintSize => PrintWidthInches > 0 && PrintHeightInches > 0;

    /// <summary>Width and height in PDF points (1/72 inch), turned for landscape.</summary>
    public (float Width, float Height) PageSize
    {
        get
        {
            var (width, height) = Paper switch
            {
                ContactSheetPaper.Legal => (612f, 1008f),
                ContactSheetPaper.Tabloid => (792f, 1224f),
                ContactSheetPaper.A4 => (595.28f, 841.89f),
                ContactSheetPaper.A3 => (841.89f, 1190.55f),
                _ => (612f, 792f)
            };
            return Landscape ? (height, width) : (width, height);
        }
    }
}

/// <summary>Where everything sits on a page, in PDF points from the top left corner.</summary>
public sealed record ContactSheetPageLayout(
    float PageWidth,
    float PageHeight,
    float Margin,
    float HeaderHeight,
    float FooterHeight,
    float Gutter,
    int Columns,
    int Rows,
    float CellWidth,
    float CellHeight,
    int CaptionLines,
    float OffsetX = 0f,
    float OffsetY = 0f,
    bool IsPrintSize = false)
{
    public const float HeaderTextSize = 9f;
    public const float CaptionTextSize = 7f;
    public const float CaptionLineHeight = 8.5f;

    public int PerPage => Columns * Rows;
    public float CaptionHeight => CaptionLines == 0 ? 0f : CaptionCellHeight(CaptionLines);
    public float PictureHeight => CellHeight - CaptionHeight;
    public float CellX(int column) => Margin + OffsetX + column * (CellWidth + Gutter);
    public float CellY(int row) => Margin + HeaderHeight + OffsetY + row * (CellHeight + Gutter);

    internal static float CaptionCellHeight(int lines) => lines == 0 ? 0f : lines * CaptionLineHeight + 3f;
}

public sealed record ContactSheetPagePlan(
    IReadOnlyList<ContactSheetCell> Cells,
    ContactSheetPageLayout? Layout,
    int PageCount,
    string Summary)
{
    public bool IsEmpty => Cells.Count == 0 || Layout is null;

    public IReadOnlyList<ContactSheetCell> CellsOnPage(int page)
        => Layout is null ? [] : Cells.Skip(page * Layout.PerPage).Take(Layout.PerPage).ToArray();
}

public sealed record ContactSheetPlan(
    IReadOnlyList<ContactSheetCell> Cells,
    int Columns,
    int Rows,
    int SheetWidthPx,
    int SheetHeightPx,
    string Summary)
{
    public bool IsEmpty => Cells.Count == 0;
}

public sealed record ContactSheetCell(
    string SourcePath,
    string FileName,
    string CaptionText,
    int Column,
    int Row);

public sealed record ContactSheetResult(
    bool Success,
    string? OutputPath,
    int CellCount,
    string Message,
    int MissingCount = 0);

public sealed class ContactSheetService
{
    private static readonly ILogger _log = Log.Get(nameof(ContactSheetService));

    public ContactSheetPlan Plan(
        IReadOnlyList<string> imagePaths,
        ContactSheetOptions? options = null)
    {
        options ??= new ContactSheetOptions();
        if (imagePaths.Count == 0)
            return new ContactSheetPlan([], 0, 0, 0, 0, Strings.ContactSheetNoImagesSelected);

        var cols = Math.Max(1, options.Columns);
        var rows = (int)Math.Ceiling((double)imagePaths.Count / cols);
        var cellW = options.ThumbnailWidth + options.MarginPx;
        var cellH = options.ThumbnailHeight + options.CaptionHeightPx + options.MarginPx;
        var sheetW = cols * cellW + options.MarginPx;
        var sheetH = rows * cellH + options.MarginPx;

        const int maxDimension = 32768;
        if (sheetW > maxDimension || sheetH > maxDimension)
            return new ContactSheetPlan([], 0, 0, 0, 0,
                Strings.Format(nameof(Strings.ContactSheetDimensionsExceededFormat), sheetW, sheetH, maxDimension));

        var cells = new List<ContactSheetCell>();
        for (var i = 0; i < imagePaths.Count; i++)
        {
            var path = imagePaths[i];
            var fileName = Path.GetFileName(path);
            var caption = BuildCaption(path, fileName, options);
            cells.Add(new ContactSheetCell(path, fileName, caption, i % cols, i / cols));
        }

        return new ContactSheetPlan(cells, cols, rows, sheetW, sheetH,
            Strings.FormatPlural(
                "ContactSheetGridSummaryFormat", cells.Count,
                cells.Count, cols, rows, sheetW, sheetH));
    }

    /// <summary>Smallest picture box, in points, worth printing: half an inch.</summary>
    internal const float MinPicturePoints = 36f;
    private const float BandHeight = 16f;
    private const float Gutter = 9f;

    /// <summary>
    /// Lays the photos out on pages of <see cref="ContactSheetOptions.Page"/>'s paper, Columns
    /// across and that many rows down. Each cell's Row is its row on its own page. Captions are
    /// read when the pages are written, so the plan never opens a photo.
    /// </summary>
    public ContactSheetPagePlan PlanPages(IReadOnlyList<string> imagePaths, ContactSheetOptions options)
    {
        var page = options.Page ?? new ContactSheetPageOptions();
        if (imagePaths.Count == 0)
            return new ContactSheetPagePlan([], null, 0, Strings.ContactSheetNoImagesSelected);

        var columns = Math.Max(1, options.Columns);
        var rows = Math.Max(1, page.Rows);
        var (width, height) = page.PageSize;
        var margin = (float)Math.Clamp(page.MarginInches, 0, 2) * 72f;
        var header = string.IsNullOrWhiteSpace(page.Header) ? 0f : BandHeight;
        var footer = string.IsNullOrWhiteSpace(page.Footer) ? 0f : BandHeight;
        var captionLines = (options.ShowFilename ? 1 : 0) + (options.ShowDimensions ? 1 : 0) + (options.ShowDateTaken ? 1 : 0);
        var layout = page.IsPrintSize
            ? PrintSizeLayout(page, width, height, margin, header, footer, captionLines)
            : GridLayout(width, height, margin, header, footer, columns, rows, captionLines);
        if (layout is null)
            return new ContactSheetPagePlan([], null, 0, Strings.ContactSheetPrintSizeDoesNotFit);
        if (layout.CellWidth < MinPicturePoints || layout.PictureHeight < MinPicturePoints)
            return new ContactSheetPagePlan([], null, 0, Strings.ContactSheetCellsTooSmall);

        var cells = new ContactSheetCell[imagePaths.Count];
        for (var i = 0; i < cells.Length; i++)
        {
            var onPage = i % layout.PerPage;
            cells[i] = new ContactSheetCell(imagePaths[i], Path.GetFileName(imagePaths[i]), "", onPage % layout.Columns, onPage / layout.Columns);
        }

        var pages = (cells.Length + layout.PerPage - 1) / layout.PerPage;
        return new ContactSheetPagePlan(cells, layout, pages,
            Strings.FormatPlural(
                "ContactSheetPageSummaryFormat", cells.Length,
                cells.Length, Strings.FormatPlural("ContactSheetPageCountFormat", pages),
                layout.Columns, layout.Rows));
    }

    private static ContactSheetPageLayout GridLayout(float width, float height, float margin, float header, float footer, int columns, int rows, int captionLines)
        => new(
            width,
            height,
            margin,
            header,
            footer,
            Gutter,
            columns,
            rows,
            (width - 2 * margin - Gutter * (columns - 1)) / columns,
            (height - 2 * margin - header - footer - Gutter * (rows - 1)) / rows,
            captionLines);

    // Picture packages: every picture is printed at the size asked for, upright or turned,
    // whichever fits more on the paper, and the block is centered inside the margins.
    private static ContactSheetPageLayout? PrintSizeLayout(ContactSheetPageOptions page, float width, float height, float margin, float header, float footer, int captionLines)
    {
        var pictureWidth = (float)page.PrintWidthInches * 72f;
        var pictureHeight = (float)page.PrintHeightInches * 72f;
        var caption = ContactSheetPageLayout.CaptionCellHeight(captionLines);
        var areaWidth = width - 2 * margin;
        var areaHeight = height - 2 * margin - header - footer;

        static int Fit(float area, float size) => size <= 0 || area < size ? 0 : (int)Math.Floor((area + Gutter) / (size + Gutter));
        var upright = (Columns: Fit(areaWidth, pictureWidth), Rows: Fit(areaHeight, pictureHeight + caption));
        var turned = (Columns: Fit(areaWidth, pictureHeight), Rows: Fit(areaHeight, pictureWidth + caption));
        var turn = turned.Columns * turned.Rows > upright.Columns * upright.Rows;
        var (columns, rows) = turn ? turned : upright;
        if (columns * rows == 0)
            return null;

        var cellWidth = turn ? pictureHeight : pictureWidth;
        var cellHeight = (turn ? pictureWidth : pictureHeight) + caption;
        return new ContactSheetPageLayout(
            width,
            height,
            margin,
            header,
            footer,
            Gutter,
            columns,
            rows,
            cellWidth,
            cellHeight,
            captionLines,
            (areaWidth - (columns * cellWidth + (columns - 1) * Gutter)) / 2,
            (areaHeight - (rows * cellHeight + (rows - 1) * Gutter)) / 2,
            IsPrintSize: true);
    }

    public ContactSheetResult Render(
        ContactSheetPlan plan,
        string outputPath,
        ContactSheetOptions? options = null,
        CancellationToken cancellationToken = default,
        IProgress<int>? progress = null)
    {
        options ??= new ContactSheetOptions();

        if (plan.IsEmpty)
            return new ContactSheetResult(false, null, 0, Strings.ContactSheetNoCells);

        try
        {
            using var sheet = new MagickImage(
                options.EffectiveBackground,
                (uint)plan.SheetWidthPx,
                (uint)plan.SheetHeightPx);

            var drawables = new Drawables();
            drawables.FillColor(options.EffectiveText);
            drawables.Font("Segoe UI");
            drawables.FontPointSize(11);

            var missing = 0;
            for (var index = 0; index < plan.Cells.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(index + 1);
                var cell = plan.Cells[index];

                var x = options.MarginPx + cell.Column * (options.ThumbnailWidth + options.MarginPx);
                var y = options.MarginPx + cell.Row * (options.ThumbnailHeight + options.CaptionHeightPx + options.MarginPx);

                try
                {
                    // A whole folder lands here, so a PDF or another held type keeps its empty box.
                    if (BackgroundDecodePolicy.GetHeldType(cell.SourcePath) is { } heldType)
                        throw new NotSupportedException(Strings.Format(nameof(Strings.ContactSheetHeldTypeFormat), heldType));

                    using var thumb = MagickSafeReader.Read(cell.SourcePath);
                    thumb.Resize(new MagickGeometry((uint)options.ThumbnailWidth, (uint)options.ThumbnailHeight)
                    {
                        FillArea = false,
                        IgnoreAspectRatio = false
                    });

                    var offsetX = x + (options.ThumbnailWidth - (int)thumb.Width) / 2;
                    var offsetY = y + (options.ThumbnailHeight - (int)thumb.Height) / 2;
                    sheet.Composite(thumb, offsetX, offsetY, CompositeOperator.Over);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning(ex, "Could not load thumbnail for contact sheet cell: {Path}", cell.SourcePath);
                    missing++;
                    drawables.FillColor(options.EffectivePlaceholder);
                    drawables.Rectangle(x, y, x + options.ThumbnailWidth, y + options.ThumbnailHeight);
                    drawables.FillColor(options.EffectiveText);
                }

                if (!string.IsNullOrWhiteSpace(cell.CaptionText))
                {
                    var captionY = y + options.ThumbnailHeight + options.CaptionHeightPx - 4;
                    drawables.Text(x, captionY, Truncate(cell.CaptionText, 40));
                }
            }

            if (!string.IsNullOrWhiteSpace(options.WatermarkText))
            {
                var watermarkColor = options.EffectiveText;
                drawables.FillColor(new MagickColor(watermarkColor.R, watermarkColor.G, watermarkColor.B, (ushort)(watermarkColor.A / 2)));
                drawables.FontPointSize(14);
                drawables.Gravity(Gravity.Southeast);
                drawables.Text(options.MarginPx, options.MarginPx, options.WatermarkText);
            }

            drawables.Draw(sheet);

            var format = ImageExportService.TryResolveFormat(Path.GetExtension(outputPath)) ?? MagickFormat.Png;
            ImageExportService.WriteAtomically(outputPath, stream => sheet.Write(stream, format));

            return new ContactSheetResult(true, outputPath, plan.Cells.Count,
                Strings.FormatPlural(
                    "ContactSheetSavedGridFormat", plan.Cells.Count,
                    plan.Cells.Count, plan.SheetWidthPx, plan.SheetHeightPx),
                missing);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Contact sheet render failed");
            return new ContactSheetResult(false, null, 0, Strings.Format(nameof(Strings.ContactSheetRenderFailedFormat), ex.Message));
        }
    }

    private static string BuildCaption(string path, string fileName, ContactSheetOptions options)
    {
        var parts = new List<string>();
        if (options.ShowFilename) parts.Add(fileName);

        if (options.ShowDimensions || options.ShowDateTaken)
        {
            try
            {
                if (BackgroundDecodePolicy.GetHeldType(path) is null)
                {
                    using var probe = MagickSafeReader.Ping(path);
                    if (options.ShowDimensions)
                    {
                        var (width, height) = MagickSafeReader.GetUprightSize(probe);
                        parts.Add(Strings.Format(nameof(Strings.ImageCompactDimensionsFormat), width, height));
                    }

                    if (options.ShowDateTaken && MetadataDate.FromExif(probe.GetExifProfile()).Value is { } taken)
                        parts.Add(taken.ToString("d", CultureInfo.CurrentCulture));
                }
            }
            catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
            {
                _log.LogWarning(ex, "Could not read dimensions for contact sheet caption: {Path}", path);
            }
        }

        return string.Join(" | ", parts);
    }

    private static string Truncate(string text, int maxLength)
        => text.Length <= maxLength ? text : text[..(maxLength - 1)] + "…";
}
