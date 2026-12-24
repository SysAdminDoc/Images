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
