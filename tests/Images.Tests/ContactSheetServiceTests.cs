using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class ContactSheetServiceTests
{
    [Fact]
    public void Plan_CreatesGridLayout()
    {
        var paths = Enumerable.Range(1, 7).Select(i => $@"C:\photos\img{i}.jpg").ToList();
        var service = new ContactSheetService();

        var plan = service.Plan(paths, new ContactSheetOptions(Columns: 3));

        Assert.Equal(7, plan.Cells.Count);
        Assert.Equal(3, plan.Columns);
        Assert.Equal(3, plan.Rows);
        Assert.True(plan.SheetWidthPx > 0);
        Assert.True(plan.SheetHeightPx > 0);
    }

    [Fact]
    public void Plan_EmptyList_ReturnsEmpty()
    {
        var service = new ContactSheetService();
        var plan = service.Plan([]);

        Assert.True(plan.IsEmpty);
        Assert.Empty(plan.Cells);
    }

    [Fact]
    public void Plan_AssignsCorrectColumnAndRow()
    {
        var paths = new[] { "a.jpg", "b.jpg", "c.jpg", "d.jpg", "e.jpg" };
        var service = new ContactSheetService();

        var plan = service.Plan(paths, new ContactSheetOptions(Columns: 2));

        Assert.Equal((0, 0), (plan.Cells[0].Column, plan.Cells[0].Row));
        Assert.Equal((1, 0), (plan.Cells[1].Column, plan.Cells[1].Row));
        Assert.Equal((0, 1), (plan.Cells[2].Column, plan.Cells[2].Row));
        Assert.Equal((1, 1), (plan.Cells[3].Column, plan.Cells[3].Row));
        Assert.Equal((0, 2), (plan.Cells[4].Column, plan.Cells[4].Row));
    }

    [Fact]
    public void Render_CreatesOutputFile()
    {
        using var temp = TestDirectory.Create();
        var img1 = WriteTestImage(temp.Path, "photo1.png");
        var img2 = WriteTestImage(temp.Path, "photo2.png");
        var outputPath = Path.Combine(temp.Path, "sheet.png");
        var service = new ContactSheetService();

        var plan = service.Plan([img1, img2], new ContactSheetOptions(Columns: 2, ThumbnailWidth: 64, ThumbnailHeight: 48));
        var result = service.Render(plan, outputPath);

        Assert.True(result.Success);
        Assert.True(File.Exists(outputPath));
        Assert.Equal(2, result.CellCount);

        using var output = new MagickImage(outputPath);
        Assert.True(output.Width > 0);
        Assert.True(output.Height > 0);
    }

    [Fact]
    public void Render_HandlesUnreadableImages()
    {
        using var temp = TestDirectory.Create();
        var good = WriteTestImage(temp.Path, "good.png");
        var bad = Path.Combine(temp.Path, "bad.png");
        File.WriteAllText(bad, "not an image");
        var outputPath = Path.Combine(temp.Path, "sheet.png");
        var service = new ContactSheetService();

        var plan = service.Plan([good, bad], new ContactSheetOptions(Columns: 2, ThumbnailWidth: 64, ThumbnailHeight: 48));
        var result = service.Render(plan, outputPath);

        Assert.True(result.Success);
        Assert.Equal(2, result.CellCount);
        Assert.True(File.Exists(outputPath));
    }

    [Fact]
    public void Plan_SummaryDescribesGrid()
    {
        var paths = Enumerable.Range(1, 6).Select(i => $"img{i}.jpg").ToList();
        var service = new ContactSheetService();
        var plan = service.Plan(paths, new ContactSheetOptions(Columns: 3));

        Assert.Contains("6 images", plan.Summary);
        Assert.Contains("3x2", plan.Summary);
    }

    [Fact]
    public void Render_DrawsTheFileNameUnderEachPhotoInTheGivenColors()
    {
        using var temp = TestDirectory.Create();
        var named = WriteTestImage(temp.Path, "50% off 'sale' [1] @home.png");
        var outputPath = Path.Combine(temp.Path, "sheet.png");
        var options = new ContactSheetOptions(
            Columns: 1,
            ThumbnailWidth: 240,
            ThumbnailHeight: 100,
            BackgroundColor: MagickColors.White,
            TextColor: MagickColors.Red,
            PlaceholderColor: MagickColors.Lime);
        var service = new ContactSheetService();

        Assert.True(service.Render(service.Plan([named], options), outputPath, options).Success);
        using var sheet = new MagickImage(outputPath);
        using var caption = sheet.CloneArea(new MagickGeometry(0, 122, sheet.Width, sheet.Height - 122));
        using var margin = sheet.CloneArea(new MagickGeometry(0, 0, sheet.Width, 18));

        Assert.True(caption.Histogram().Where(entry => entry.Key.R > 60000 && entry.Key.G < 20000).Sum(entry => (long)entry.Value) > 40);
        Assert.Equal(1u, margin.TotalColors);

        Assert.True(service.Render(service.Plan([named], options with { ShowFilename = false }), outputPath, options).Success);
        using var bare = new MagickImage(outputPath);
        using var noCaption = bare.CloneArea(new MagickGeometry(0, 122, bare.Width, bare.Height - 122));
        Assert.Equal(1u, noCaption.TotalColors);
    }

    [Fact]
    public void Render_CountsEmptyBoxesAndNeverDecodesAHeldType()
    {
        using var temp = TestDirectory.Create();
        var good = WriteTestImage(temp.Path, "good.png");
        // This drawing opens fine on its own, so only the hold on its type can keep it off the sheet.
        var drawing = temp.WriteFile("drawing.svg", """<svg xmlns="http://www.w3.org/2000/svg" width="40" height="30"><rect width="40" height="30" fill="red"/></svg>""");
        var disguised = Path.Combine(temp.Path, "disguised.png");
        File.WriteAllText(disguised, "%!PS-Adobe-3.0\nshowpage");
        var gone = Path.Combine(temp.Path, "gone.png");
        var outputPath = Path.Combine(temp.Path, "sheet.png");
        var options = new ContactSheetOptions(Columns: 4, ThumbnailWidth: 40, ThumbnailHeight: 30, ShowDimensions: true, PlaceholderColor: MagickColors.Lime);
        var service = new ContactSheetService();
        var reached = new List<int>();

        var plan = service.Plan([good, drawing, disguised, gone], options);
        var result = service.Render(plan, outputPath, options, progress: new Recorder(reached));

        Assert.True(result.Success, result.Message);
        Assert.Equal(3, result.MissingCount);
        Assert.Equal([1, 2, 3, 4], reached);
        Assert.Equal(["good.png | 32x24", "drawing.svg", "disguised.png", "gone.png"], plan.Cells.Select(cell => cell.CaptionText));
        using var sheet = new MagickImage(outputPath);
        using var pixels = sheet.GetPixels();
        Assert.Equal(MagickColors.Lime, pixels.GetPixel(20 + 60 + 20, 20 + 15)!.ToColor());
    }

    [Fact]
    public void Render_StopsWhenCanceledAndLeavesNoFile()
    {
        using var temp = TestDirectory.Create();
        var photo = WriteTestImage(temp.Path, "photo.png");
        var outputPath = Path.Combine(temp.Path, "sheet.png");
        var service = new ContactSheetService();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        Assert.Throws<OperationCanceledException>(() => service.Render(service.Plan([photo]), outputPath, cancellationToken: canceled.Token));

        Assert.Equal([photo], Directory.GetFiles(temp.Path));
    }

    // V50-30: 100 photos at 4 x 5 on A4 make five pages that Windows' own PDF engine opens, with
    // the big photo cut to its cell at 300 dpi, real text for captions, header and footer on every
    // page, and a canceled write that leaves nothing behind.
    [Fact]
    public async Task APdfSheet_Of100PhotosAt4x5OnA4_HasFivePagesWithTextAndPhotosScaledTo300Dpi()
    {
        using var temp = TestDirectory.Create();
        var photos = new List<string>();
        using (var big = new MagickImage(MagickColors.Red, 2000, 1500))
        {
            photos.Add(Path.Combine(temp.Path, "big-000.jpg"));
            big.Write(photos[0], MagickFormat.Jpeg);
        }

        using (var small = new MagickImage(MagickColors.Blue, 40, 30))
        {
            for (var i = 1; i < 100; i++)
            {
                photos.Add(Path.Combine(temp.Path, $"photo-{i:000}.jpg"));
                small.Write(photos[^1], MagickFormat.Jpeg);
            }
        }

        var options = new ContactSheetOptions(Columns: 4, Page: new ContactSheetPageOptions(ContactSheetPaper.A4, Rows: 5));
        var service = new ContactSheetService();
        var plan = service.PlanPages(photos, options);
        var layout = plan.Layout!;
        var output = Path.Combine(temp.Path, "sheet.pdf");
        var reached = new List<int>();

        var result = PdfContactSheetWriter.Write(plan, output, options, TestContext.Current.CancellationToken, new Recorder(reached), new DateTime(2026, 12, 25));

        Assert.True(result.Success, result.Message);
        Assert.Equal(0, result.MissingCount);
        Assert.Equal(5, plan.PageCount);
        Assert.Equal(100, reached[^1]);

        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(output);
        var pdf = await Windows.Data.Pdf.PdfDocument.LoadFromFileAsync(file);
        Assert.Equal(5u, pdf.PageCount);
        using (var first = pdf.GetPage(0))
        {
            Assert.Equal(841.89 / 595.28, first.Size.Height / first.Size.Width, 2);
            using var png = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await first.RenderToStreamAsync(png, new Windows.Data.Pdf.PdfPageRenderOptions { DestinationWidth = 595 });
            var bytes = new byte[png.Size];
            using (var read = png.GetInputStreamAt(0).AsStreamForRead())
                read.ReadExactly(bytes);
            using var page = new MagickImage(bytes);
            var scale = page.Width / layout.PageWidth;
            var center = page.GetPixels().GetPixel(
                (int)((layout.CellX(0) + layout.CellWidth / 2) * scale),
                (int)((layout.CellY(0) + layout.PictureHeight / 2) * scale)).ToColor()!;
            Assert.True(center.R > center.B * 2, $"The first cell should show the red photo, got {center}.");
        }

        var raw = File.ReadAllBytes(output);
        var latin = System.Text.Encoding.Latin1.GetString(raw);
        // Skia keeps page sizes to a fixed-point grid, so A4 comes out within a tenth of a point.
        var mediaBox = System.Text.RegularExpressions.Regex.Match(latin, @"/MediaBox \[0 0 ([\d.]+) ([\d.]+)\]");
        Assert.True(mediaBox.Success, "The pages have no MediaBox.");
        Assert.Equal(595.28, double.Parse(mediaBox.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), 0.1);
        Assert.Equal(841.89, double.Parse(mediaBox.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture), 0.1);
        var widths = System.Text.RegularExpressions.Regex.Matches(latin, @"/Subtype /Image[^>]*?/Width (\d+)")
            .Select(match => int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
            .ToList();
        Assert.Contains((int)Math.Ceiling(layout.CellWidth / 72 * 300), widths);
        Assert.DoesNotContain(widths, width => width > 600);

        var content = string.Concat(InflatedStreams(raw));
        Assert.Contains("beginbf", content, StringComparison.Ordinal);
        Assert.True(CountOf(content, "BT") >= 5 * (20 + 2), "Each page should carry 20 captions, a header and a footer as text.");

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => PdfContactSheetWriter.Write(plan, Path.Combine(temp.Path, "canceled.pdf"), options, canceled.Token));
        Assert.DoesNotContain(Directory.GetFiles(temp.Path), path => path.EndsWith(".tmp", StringComparison.Ordinal) || path.EndsWith("canceled.pdf", StringComparison.Ordinal));
    }

    private static IEnumerable<string> InflatedStreams(byte[] pdf)
    {
        var text = System.Text.Encoding.Latin1.GetString(pdf);
        for (var at = text.IndexOf("stream\n", StringComparison.Ordinal); at >= 0; at = text.IndexOf("stream\n", at + 1, StringComparison.Ordinal))
        {
            if (at >= 3 && text.AsSpan(at - 3, 3).SequenceEqual("end")) continue;
            var start = at + "stream\n".Length;
            var end = text.IndexOf("endstream", start, StringComparison.Ordinal);
            if (end < 0) yield break;
            string? inflated = null;
            try
            {
                using var zlib = new System.IO.Compression.ZLibStream(new MemoryStream(pdf, start, end - start), System.IO.Compression.CompressionMode.Decompress);
                using var reader = new StreamReader(zlib, System.Text.Encoding.Latin1);
                inflated = reader.ReadToEnd();
            }
            catch (InvalidDataException)
            {
            }

            if (inflated is not null) yield return inflated;
        }
    }

    private static int CountOf(string text, string op)
        => System.Text.RegularExpressions.Regex.Matches(text, $@"(?<![A-Za-z]){op}(?![A-Za-z])").Count;

    private sealed class Recorder(List<int> values) : IProgress<int>
    {
        public void Report(int value) => values.Add(value);
    }

    private static string WriteTestImage(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        using var image = new MagickImage(MagickColors.Blue, 32, 24) { Format = MagickFormat.Png };
        image.Write(path);
        return path;
    }
}
