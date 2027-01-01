using System.Globalization;
using System.IO;
using ImageMagick;
using Images.Localization;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Images.Services;

/// <summary>
/// V50-30: writes a contact sheet as PDF pages through Skia's PDF backend, which ships with the
/// viewer already, so there's no second PDF library. Text stays text with its font embedded, so
/// captions, headers and footers can be selected and searched. Each photo is scaled to its cell at
/// 300 dpi, turned to sRGB, stripped of its metadata (a GPS position never rides along inside the
/// PDF) and embedded as JPEG. Pages are white with dark text, since they're meant for paper.
/// </summary>
internal static class PdfContactSheetWriter
{
    public const int PrintDpi = 300;
    private const int JpegQuality = 90;

    private static readonly ILogger _log = Log.Get(nameof(PdfContactSheetWriter));
    private static readonly SKColor Ink = new(0x20, 0x20, 0x20);
    private static readonly SKColor Placeholder = new(0xE4, 0xE4, 0xE4);

    public static ContactSheetResult Write(
        ContactSheetPagePlan plan,
        string outputPath,
        ContactSheetOptions options,
        CancellationToken cancellationToken = default,
        IProgress<int>? progress = null,
        DateTime? today = null)
    {
        if (plan.IsEmpty || plan.Layout is not { } layout)
            return new ContactSheetResult(false, null, 0, Strings.ContactSheetNoCells);

        var page = options.Page ?? new ContactSheetPageOptions();
        var folder = FolderName(plan.Cells[0].SourcePath);
        var date = (today ?? DateTime.Now).ToString("d", CultureInfo.CurrentCulture);
        var missing = 0;
        try
        {
            ImageExportService.WriteAtomically(outputPath, stream =>
            {
                var metadata = new SKDocumentPdfMetadata(PrintDpi, JpegQuality)
                {
                    Title = Path.GetFileNameWithoutExtension(outputPath),
                    Creator = "Images",
                    Producer = "Images",
                    Creation = DateTime.Now,
                    Modified = DateTime.Now
                };
                using var document = SKDocument.CreatePdf(stream, metadata);
                using var typeface = SKTypeface.FromFamilyName("Segoe UI");
                using var bandFont = new SKFont(typeface, ContactSheetPageLayout.HeaderTextSize);
                using var captionFont = new SKFont(typeface, ContactSheetPageLayout.CaptionTextSize);
                using var ink = new SKPaint { Color = Ink, IsAntialias = true };
                using var placeholder = new SKPaint { Color = Placeholder };
                try
                {
                    var index = 0;
                    for (var pageIndex = 0; pageIndex < plan.PageCount; pageIndex++)
                    {
                        var canvas = document.BeginPage(layout.PageWidth, layout.PageHeight);
                        var contentWidth = layout.PageWidth - 2 * layout.Margin;
                        var tokens = (folder, date, pageIndex + 1, plan.PageCount);

                        if (layout.HeaderHeight > 0)
                        {
                            var header = Fit(Expand(page.Header, tokens), bandFont, contentWidth);
                            canvas.DrawText(header, layout.Margin, layout.Margin + ContactSheetPageLayout.HeaderTextSize, bandFont, ink);
                        }

                        if (layout.FooterHeight > 0)
                        {
                            var footer = Fit(Expand(page.Footer, tokens), bandFont, contentWidth);
                            canvas.DrawText(footer, layout.PageWidth - layout.Margin - bandFont.MeasureText(footer), layout.PageHeight - layout.Margin - 2f, bandFont, ink);
                        }

                        foreach (var cell in plan.CellsOnPage(pageIndex))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            progress?.Report(++index);
                            if (!DrawCell(canvas, cell, layout, options, captionFont, ink, placeholder))
                                missing++;
                        }

                        document.EndPage();
                    }

                    document.Close();
                }
                catch
                {
                    document.Abort();
                    throw;
                }
            });

            return new ContactSheetResult(true, outputPath, plan.Cells.Count,
                Strings.FormatPlural(
                    "ContactSheetSavedPdfFormat", plan.Cells.Count,
                    plan.Cells.Count, Strings.FormatPlural("ContactSheetPageCountFormat", plan.PageCount)),
                missing);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "PDF contact sheet failed");
            return new ContactSheetResult(false, null, 0, Strings.Format(nameof(Strings.ContactSheetRenderFailedFormat), ex.Message));
        }
    }

    /// <summary>Draws one photo and its caption. False when the photo couldn't be read and the cell got an empty box.</summary>
    private static bool DrawCell(
        SKCanvas canvas,
        ContactSheetCell cell,
        ContactSheetPageLayout layout,
        ContactSheetOptions options,
        SKFont captionFont,
        SKPaint ink,
        SKPaint placeholder)
    {
        var x = layout.CellX(cell.Column);
        var y = layout.CellY(cell.Row);
        var lines = new List<string>(3);
        if (options.ShowFilename)
            lines.Add(cell.FileName);

        var drawn = true;
        try
        {
            // A whole folder lands here, so a PDF or another held type keeps its empty box.
            if (BackgroundDecodePolicy.GetHeldType(cell.SourcePath) is { } heldType)
                throw new NotSupportedException(Strings.Format(nameof(Strings.ContactSheetHeldTypeFormat), heldType));

            using var photo = MagickSafeReader.Read(cell.SourcePath);
            if (options.ShowDimensions)
                lines.Add(Strings.Format(nameof(Strings.ImageDimensionsFormat), photo.Width, photo.Height));
            if (options.ShowDateTaken && MetadataDate.FromExif(photo.GetExifProfile()).Value is { } taken)
                lines.Add(taken.ToString("g", CultureInfo.CurrentCulture));

            var scale = Math.Min(layout.CellWidth / photo.Width, layout.PictureHeight / photo.Height);
            var width = (float)(photo.Width * scale);
            var height = (float)(photo.Height * scale);
            using var image = SKImage.FromEncodedData(ToPrintJpeg(photo, width, height))
                ?? throw new InvalidDataException(Strings.ContactSheetScaledPhotoUnreadable);
            // Sat on the caption, so a wide photo has no gap above its name and names line up in a row.
            canvas.DrawImage(image, SKRect.Create(x + (layout.CellWidth - width) / 2, y + layout.PictureHeight - height, width, height));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Could not draw a contact sheet cell: {Path}", cell.SourcePath);
            canvas.DrawRect(SKRect.Create(x, y, layout.CellWidth, layout.PictureHeight), placeholder);
            drawn = false;
        }

        for (var line = 0; line < lines.Count; line++)
        {
            var baseline = y + layout.PictureHeight + 1.5f + (line + 1) * ContactSheetPageLayout.CaptionLineHeight - 1.5f;
            canvas.DrawText(Fit(lines[line], captionFont, layout.CellWidth), x, baseline, captionFont, ink);
        }

        return drawn;
    }

    /// <summary>The photo at its printed size in points, sampled at 300 dpi and never enlarged.</summary>
    internal static byte[] ToPrintJpeg(MagickImage photo, float widthPoints, float heightPoints)
    {
        var target = new MagickGeometry(
            (uint)Math.Max(1, Math.Ceiling(widthPoints / 72f * PrintDpi)),
            (uint)Math.Max(1, Math.Ceiling(heightPoints / 72f * PrintDpi)))
        {
            Greater = true
        };
        photo.Resize(target);
        ImageLoader.TransformToSrgbIfProfiled(photo);
        if (photo.ColorSpace is not (ColorSpace.sRGB or ColorSpace.Gray))
            photo.ColorSpace = ColorSpace.sRGB;
        if (photo.HasAlpha)
        {
            photo.BackgroundColor = MagickColors.White;
            photo.Alpha(AlphaAction.Remove);
        }

        photo.Strip();
        photo.Quality = JpegQuality;
        return photo.ToByteArray(MagickFormat.Jpeg);
    }

    internal static string Expand(string template, (string Folder, string Date, int Page, int Pages) tokens)
        => template
            .Replace("{folder}", tokens.Folder, StringComparison.OrdinalIgnoreCase)
            .Replace("{date}", tokens.Date, StringComparison.OrdinalIgnoreCase)
            .Replace("{pages}", tokens.Pages.ToString(CultureInfo.CurrentCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{page}", tokens.Page.ToString(CultureInfo.CurrentCulture), StringComparison.OrdinalIgnoreCase);

    internal static string FolderName(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory))
            return "";
        var name = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return string.IsNullOrEmpty(name) ? directory : name;
    }

    /// <summary>Cuts text with an ellipsis so it fits the width.</summary>
    private static string Fit(string text, SKFont font, float maxWidth)
    {
        if (font.MeasureText(text) <= maxWidth)
            return text;

        var length = text.Length;
        while (length > 1 && font.MeasureText(string.Concat(text.AsSpan(0, length), "…")) > maxWidth)
            length--;
        return string.Concat(text.AsSpan(0, length), "…");
    }
}
