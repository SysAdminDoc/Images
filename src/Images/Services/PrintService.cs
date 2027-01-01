using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Printing;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// V15-10: prints the current image via <see cref="PrintDialog"/>. Single page, fit-to-page
/// with margin, and a landscape page for a wide picture unless the person picks otherwise in the
/// system print dialog, which also chooses paper and DPI.
/// </summary>
public static class PrintService
{
    private const double MarginInches = 0.5;
    private const double DIU_PER_INCH = 96.0; // WPF device-independent units per inch

    /// <summary>
    /// Prints <paramref name="source"/> through the system print dialog. Returns true if the
    /// user confirmed and the job was queued; false if they cancelled. Exceptions surface to the
    /// caller so the viewer's toast-on-failure path stays in charge.
    /// </summary>
    public static bool Print(BitmapSource source, string documentTitle)
    {
        ArgumentNullException.ThrowIfNull(source);

        var dlg = new PrintDialog();
        AskForOrientation(dlg, source);
        if (dlg.ShowDialog() != true) return false;

        PrintWithDialog(source, documentTitle, dlg);
        return true;
    }

    public static void PrintDefault(BitmapSource source, string documentTitle)
    {
        ArgumentNullException.ThrowIfNull(source);

        var dlg = new PrintDialog
        {
            PrintQueue = LocalPrintServer.GetDefaultPrintQueue()
        };
        AskForOrientation(dlg, source);
        PrintWithDialog(source, documentTitle, dlg);
    }

    /// <summary>V140-222: a picture wider than it is tall goes on a landscape page.</summary>
    internal static PageOrientation OrientationFor(int pixelWidth, int pixelHeight)
        => pixelWidth > pixelHeight ? PageOrientation.Landscape : PageOrientation.Portrait;

    // Assigning the ticket back makes the dialog measure its printable area again for the new
    // orientation; changing the ticket in place leaves the old size behind.
    internal static void AskForOrientation(PrintDialog dialog, BitmapSource source)
    {
        var ticket = dialog.PrintTicket;
        ticket.PageOrientation = OrientationFor(source.PixelWidth, source.PixelHeight);
        dialog.PrintTicket = ticket;
    }

    private static void PrintWithDialog(BitmapSource source, string documentTitle, PrintDialog dlg)
    {
        var pageWidth = dlg.PrintableAreaWidth;
        var pageHeight = dlg.PrintableAreaHeight;
        var marginDiu = MarginInches * DIU_PER_INCH;

        var contentW = Math.Max(1.0, pageWidth - marginDiu * 2);
        var contentH = Math.Max(1.0, pageHeight - marginDiu * 2);

        // Scale-to-fit inside margins; never upscale past 1:1 (printing a small PNG full-bleed
        // would look absurd — respect the user's pixel density).
        var fitScale = Math.Min(contentW / source.PixelWidth, contentH / source.PixelHeight);
        if (fitScale > 1.0) fitScale = 1.0;

        var renderedW = source.PixelWidth * fitScale;
        var renderedH = source.PixelHeight * fitScale;

        var image = new Image
        {
            Source = source,
            Width = renderedW,
            Height = renderedH,
            Stretch = Stretch.Uniform,
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);

        // Center the image on the page.
        var canvas = new System.Windows.Controls.Canvas
        {
            Width = pageWidth,
            Height = pageHeight,
            Background = Brushes.White,
        };
        System.Windows.Controls.Canvas.SetLeft(image, (pageWidth - renderedW) / 2);
        System.Windows.Controls.Canvas.SetTop(image, (pageHeight - renderedH) / 2);
        canvas.Children.Add(image);

        canvas.Measure(new Size(pageWidth, pageHeight));
        canvas.Arrange(new Rect(0, 0, pageWidth, pageHeight));

        dlg.PrintVisual(canvas, documentTitle);
    }

    /// <summary>WPF units (1/96 inch) per PDF point (1/72 inch).</summary>
    internal const double DipPerPoint = 96.0 / 72.0;
    private const int PrintDpi = 300;
    private static readonly ILogger _log = Log.Get(nameof(PrintService));

    /// <summary>
    /// V50-31: reads the photos of one page of a print layout, each scaled to 300 dpi of its cell
    /// (twice that when it fills the cell, so the crop still has the pixels). Thread-agnostic; the
    /// bitmaps come back frozen. A photo that can't be read comes back without a bitmap.
    /// </summary>
    internal static IReadOnlyList<PrintCellContent> DecodePage(ContactSheetPagePlan plan, ContactSheetOptions options, int pageIndex, bool fill, CancellationToken cancellationToken)
    {
        var layout = plan.Layout ?? throw new InvalidOperationException(Strings.PrintNoPages);
        var cells = plan.CellsOnPage(pageIndex);
        var contents = new PrintCellContent[cells.Count];
        Parallel.For(
            0,
            cells.Count,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 1, 1, 4), CancellationToken = cancellationToken },
            index => contents[index] = DecodeCell(cells[index], layout, options, fill));
        return contents;
    }

    private static PrintCellContent DecodeCell(ContactSheetCell cell, ContactSheetPageLayout layout, ContactSheetOptions options, bool fill)
    {
        var caption = new List<string>(3);
        if (options.ShowFilename)
            caption.Add(cell.FileName);

        BitmapSource? bitmap = null;
        try
        {
            if (BackgroundDecodePolicy.GetHeldType(cell.SourcePath) is { } heldType)
                throw new NotSupportedException(Strings.Format(nameof(Strings.ContactSheetHeldTypeFormat), heldType));

            var edge = (int)Math.Min(12000, Math.Ceiling(Math.Max(layout.CellWidth, layout.PictureHeight) / 72 * PrintDpi * (fill ? 2 : 1)));
            bitmap = ImageLoader.LoadPreviewImage(cell.SourcePath, edge) as BitmapSource
                ?? throw new InvalidDataException(Strings.PrintBitmapDecodeFailed);

            // A print size is a real paper size, so a portrait photo turns to fill a landscape print.
            if (layout.IsPrintSize &&
                layout.CellWidth != layout.PictureHeight &&
                bitmap.PixelWidth != bitmap.PixelHeight &&
                bitmap.PixelWidth > bitmap.PixelHeight != layout.CellWidth > layout.PictureHeight)
            {
                var turned = new TransformedBitmap(bitmap, new RotateTransform(90));
                turned.Freeze();
                bitmap = turned;
            }
            else if (!bitmap.IsFrozen && bitmap.CanFreeze)
            {
                bitmap.Freeze();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Could not read a photo for a print layout: {Path}", cell.SourcePath);
        }

        if (options.ShowDimensions || options.ShowDateTaken)
        {
            try
            {
                if (BackgroundDecodePolicy.GetHeldType(cell.SourcePath) is null)
                {
                    using var probe = MagickSafeReader.Ping(cell.SourcePath);
                    if (options.ShowDimensions)
                    {
                        var (width, height) = MagickSafeReader.GetUprightSize(probe);
                        caption.Add(Strings.Format(nameof(Strings.ImageDimensionsFormat), width, height));
                    }

                    if (options.ShowDateTaken && MetadataDate.FromExif(probe.GetExifProfile()).Value is { } taken)
                        caption.Add(taken.ToString("g", System.Globalization.CultureInfo.CurrentCulture));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Could not read the caption facts for a print layout: {Path}", cell.SourcePath);
            }
        }

        return new PrintCellContent(cell, bitmap, caption);
    }

    /// <summary>
    /// V50-31: one page of a print layout as a <see cref="System.Windows.Controls.Canvas"/>, built on the UI thread (a FixedPage would nest inside the page XPS makes of it). The
    /// preview shows the same page the printer gets. In fit mode a photo never grows past one pixel
    /// per WPF unit, the rule the one-photo print has always used, so a 1-up page with normal
    /// margins and no captions prints the same picture as Print.
    /// </summary>
    internal static System.Windows.Controls.Canvas BuildPage(
        ContactSheetPagePlan plan,
        ContactSheetOptions options,
        int pageIndex,
        IReadOnlyList<PrintCellContent> contents,
        PrintAlignment alignment,
        bool fill,
        DateTime today)
    {
        var layout = plan.Layout ?? throw new InvalidOperationException(Strings.PrintNoPages);
        var pageOptions = options.Page ?? new ContactSheetPageOptions();
        var page = new System.Windows.Controls.Canvas
        {
            Width = layout.PageWidth * DipPerPoint,
            Height = layout.PageHeight * DipPerPoint,
            Background = Brushes.White
        };
        var ink = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20));
        ink.Freeze();
        var tokens = (
            contents.Count == 0 ? "" : PdfContactSheetWriter.FolderName(contents[0].Cell.SourcePath),
            today.ToString("d", System.Globalization.CultureInfo.CurrentCulture),
            pageIndex + 1,
            plan.PageCount);
        var contentWidth = layout.PageWidth - 2 * layout.Margin;

        if (layout.HeaderHeight > 0)
            AddText(page, PdfContactSheetWriter.Expand(pageOptions.Header, tokens), layout.Margin, layout.Margin, contentWidth, ContactSheetPageLayout.HeaderTextSize, TextAlignment.Left, ink);
        if (layout.FooterHeight > 0)
            AddText(page, PdfContactSheetWriter.Expand(pageOptions.Footer, tokens), layout.Margin, layout.PageHeight - layout.Margin - layout.FooterHeight + 3, contentWidth, ContactSheetPageLayout.HeaderTextSize, TextAlignment.Right, ink);

        foreach (var content in contents)
        {
            var x = layout.CellX(content.Cell.Column);
            var y = layout.CellY(content.Cell.Row);
            var boxWidth = layout.CellWidth * DipPerPoint;
            var boxHeight = layout.PictureHeight * DipPerPoint;

            if (content.Bitmap is not { } bitmap)
            {
                var empty = new System.Windows.Shapes.Rectangle
                {
                    Width = boxWidth,
                    Height = boxHeight,
                    Fill = new SolidColorBrush(Color.FromRgb(0xE4, 0xE4, 0xE4))
                };
                Place(page, empty, x * DipPerPoint, y * DipPerPoint);
            }
            else if (fill)
            {
                var image = NewImage(bitmap, boxWidth, boxHeight, Stretch.UniformToFill);
                var clip = new Border { Width = boxWidth, Height = boxHeight, ClipToBounds = true, Child = image };
                Place(page, clip, x * DipPerPoint, y * DipPerPoint);
            }
            else
            {
                var scale = Math.Min(1.0, Math.Min(boxWidth / bitmap.PixelWidth, boxHeight / bitmap.PixelHeight));
                var width = bitmap.PixelWidth * scale;
                var height = bitmap.PixelHeight * scale;
                var top = alignment switch
                {
                    PrintAlignment.Top => 0,
                    PrintAlignment.Bottom => boxHeight - height,
                    _ => (boxHeight - height) / 2
                };
                Place(page, NewImage(bitmap, width, height, Stretch.Fill), x * DipPerPoint + (boxWidth - width) / 2, y * DipPerPoint + top);
            }

            for (var line = 0; line < content.Caption.Count; line++)
            {
                AddText(page, content.Caption[line], x, y + layout.PictureHeight + 1.5f + line * ContactSheetPageLayout.CaptionLineHeight,
                    layout.CellWidth, ContactSheetPageLayout.CaptionTextSize, TextAlignment.Left, ink);
            }
        }

        return page;
    }

    private static Image NewImage(BitmapSource bitmap, double width, double height, Stretch stretch)
    {
        var image = new Image { Source = bitmap, Width = width, Height = height, Stretch = stretch };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        return image;
    }

    private static void AddText(System.Windows.Controls.Canvas page, string text, float x, float y, float width, float size, TextAlignment alignment, Brush ink)
    {
        var block = new TextBlock
        {
            Text = text,
            Width = width * DipPerPoint,
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = size * DipPerPoint,
            Foreground = ink,
            TextAlignment = alignment,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap
        };
        Place(page, block, x * DipPerPoint, y * DipPerPoint);
    }

    private static void Place(System.Windows.Controls.Canvas page, UIElement element, double left, double top)
    {
        System.Windows.Controls.Canvas.SetLeft(element, left);
        System.Windows.Controls.Canvas.SetTop(element, top);
        page.Children.Add(element);
    }

    /// <summary>
    /// V50-31: sends a print layout to a printer the person picks. The ticket asks for the layout's
    /// paper and orientation first, and pages are written one at a time so the window stays
    /// responsive. False when the dialog was canceled or the job was canceled.
    /// </summary>
    internal static Task<bool> PrintPagesAsync(DocumentPaginator paginator, ContactSheetPageOptions page, string title)
    {
        var dialog = new PrintDialog();
        dialog.PrintTicket.PageMediaSize = MediaSize(page.Paper);
        dialog.PrintTicket.PageOrientation = page.Landscape ? PageOrientation.Landscape : PageOrientation.Portrait;
        if (dialog.ShowDialog() != true)
            return Task.FromResult(false);

        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = PrintQueue.CreateXpsDocumentWriter(dialog.PrintQueue);
        writer.WritingCompleted += (_, e) =>
        {
            if (e.Error is not null)
                done.TrySetException(e.Error);
            else
                done.TrySetResult(!e.Cancelled);
        };
        dialog.PrintQueue.CurrentJobSettings.Description = title;
        writer.WriteAsync(paginator, dialog.PrintTicket);
        return done.Task;
    }

    internal static PageMediaSize MediaSize(ContactSheetPaper paper)
    {
        var (width, height) = new ContactSheetPageOptions(paper).PageSize;
        var name = paper switch
        {
            ContactSheetPaper.Legal => PageMediaSizeName.NorthAmericaLegal,
            ContactSheetPaper.Tabloid => PageMediaSizeName.NorthAmericaTabloid,
            ContactSheetPaper.A4 => PageMediaSizeName.ISOA4,
            ContactSheetPaper.A3 => PageMediaSizeName.ISOA3,
            _ => PageMediaSizeName.NorthAmericaLetter
        };
        return new PageMediaSize(name, width * DipPerPoint, height * DipPerPoint);
    }
}

public enum PrintAlignment
{
    Center,
    Top,
    Bottom
}

/// <summary>One cell of a print layout: the photo (null when it couldn't be read) and its caption lines.</summary>
internal sealed record PrintCellContent(ContactSheetCell Cell, BitmapSource? Bitmap, IReadOnlyList<string> Caption);

/// <summary>
/// V50-31: pages a print layout for the printer. Each page reads its own photos when the printer
/// asks for it, so a long job never holds every photo in memory.
/// </summary>
internal sealed class PhotoLayoutPaginator(
    ContactSheetPagePlan plan,
    ContactSheetOptions options,
    PrintAlignment alignment,
    bool fill,
    DateTime today) : DocumentPaginator
{
    private readonly ContactSheetPageLayout _layout = plan.Layout ?? throw new ArgumentException(Strings.PrintNoPages, nameof(plan));

    public override DocumentPage GetPage(int pageNumber)
    {
        if (pageNumber < 0 || pageNumber >= plan.PageCount)
            return DocumentPage.Missing;

        var page = PrintService.BuildPage(plan, options, pageNumber, PrintService.DecodePage(plan, options, pageNumber, fill, CancellationToken.None), alignment, fill, today);
        var size = PageSize;
        page.Measure(size);
        page.Arrange(new Rect(size));
        page.UpdateLayout();
        return new DocumentPage(page, size, new Rect(size), new Rect(size));
    }

    public override bool IsPageCountValid => true;

    public override int PageCount => plan.PageCount;

    public override Size PageSize
    {
        get => new(_layout.PageWidth * PrintService.DipPerPoint, _layout.PageHeight * PrintService.DipPerPoint);
        set { }
    }

    public override IDocumentPaginatorSource? Source => null;
}
