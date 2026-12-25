using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Media.Imaging;
using Images.Services;

namespace Images.Tests;

public sealed class ScalableDrawingTests
{
    private const string Shapes = """
        <rect width="48" height="24" fill="#fff"/>
        <circle cx="16" cy="12" r="8" fill="#c00"/>
        <path d="M28 4L44 20" stroke="#00c" stroke-width="1mm"/>
        <text x="27" y="22" font-size="6pt" font-family="Arial">Ab</text>
        """;

    [Theory]
    [InlineData("drawing.svg")]
    [InlineData("DRAWING.SVG")]
    [InlineData("drawing.svgz")]
    public void Load_KeepsTheDrawing(string name)
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, name);
        File.WriteAllBytes(path, name.EndsWith('z') ? Compress(Svg("""width="48" height="24" """)) : Svg("""width="48" height="24" """));

        var loaded = ImageLoader.Load(path);
        // The file isn't needed any more, so changing it can't mix two versions on screen.
        File.Delete(path);

        Assert.NotNull(loaded.Drawing);
        var drawn = loaded.Drawing.Draw(480, invertColors: false);
        Assert.Equal((480, 240), (drawn.PixelWidth, drawn.PixelHeight));
        Assert.True(drawn.IsFrozen);
    }

    [Fact]
    public void Load_HasNoDrawingForPixels()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "photo.png");
        using (var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 4, 4))
            image.Write(path);

        Assert.Null(ImageLoader.Load(path).Drawing);
    }

    [Theory]
    [InlineData("""width="48" height="24" """)]
    [InlineData("""viewBox="0 0 48 24" """)]
    [InlineData("""width="96" height="48" viewBox="0 0 48 24" """)]
    [InlineData("""width="20mm" height="10mm" viewBox="0 0 48 24" """)]
    [InlineData("""width="100%" height="100%" viewBox="0 0 48 24" """)]
    [InlineData("""width="50.4" height="25.3" viewBox="-1 -1 50 25" """)]
    public void Draw_MakesTheSamePictureWithMorePixels(string size)
    {
        var bytes = Svg(size);
        var original = ImageLoader.LoadRasterBytes(bytes, "drawing.svg", ".svg");

        var drawn = original.Drawing!.Draw(original.PixelWidth * 8, invertColors: false);

        Assert.Equal((original.PixelWidth * 8, original.PixelHeight * 8), (drawn.PixelWidth, drawn.PixelHeight));
        Assert.InRange(AverageDifference((BitmapSource)original.Image, drawn, 8), 0, 6);
    }

    [Fact]
    public void ADocumentPage_IsDrawnAgainFromItsFile_SharperThanTheFirstPictureScaledUp()
    {
        Assert.SkipUnless(CodecRuntime.Configure().GhostscriptAvailable, "Ghostscript isn't staged in this checkout.");
        using var temp = TestDirectory.Create();
        // A black bar whose left edge falls partway into a pixel at both densities.
        var path = temp.WriteFile("edge.pdf", EdgePdf);
        var loaded = ImageLoader.Load(path);
        var drawing = Assert.IsType<ScalableDrawing>(loaded.Drawing);

        var drawn = drawing.Draw(loaded.PixelWidth * 4, invertColors: false);

        // 100 points at 144 DPI is 200 pixels, and at four times the density 800.
        Assert.Equal((200, 800, 800), (loaded.PixelWidth, drawn.PixelWidth, drawn.PixelHeight));
        var first = (BitmapSource)loaded.Image;
        using var upscaled = new ImageMagick.MagickImage(
            Pixels(first),
            new ImageMagick.PixelReadSettings((uint)first.PixelWidth, (uint)first.PixelHeight, ImageMagick.StorageType.Char, ImageMagick.PixelMapping.BGRA));
        upscaled.FilterType = ImageMagick.FilterType.Triangle;
        upscaled.Resize(800, 800);
        var scaledUp = upscaled.GetPixelsUnsafe().ToByteArray(ImageMagick.PixelMapping.BGRA)!;
        Assert.True(
            SteepestStep(Pixels(drawn), 800) > SteepestStep(scaledUp, 800) + 40,
            $"redrawn {SteepestStep(Pixels(drawn), 800)}, scaled up {SteepestStep(scaledUp, 800)}");

        // A file changed since it opened isn't mixed into the picture on screen.
        File.AppendAllText(path, "\n% edited\n");
        Assert.Throws<InvalidOperationException>(() => drawing.Draw(400, invertColors: false));
    }

    // The biggest change between neighbors across the middle row, in the green channel.
    private static int SteepestStep(byte[] bgra, int width)
    {
        var row = width / 2 * width * 4;
        var steepest = 0;
        for (var x = 0; x + 1 < width; x++)
            steepest = Math.Max(steepest, Math.Abs(bgra[row + (x + 1) * 4 + 1] - bgra[row + x * 4 + 1]));
        return steepest;
    }

    private const string EdgePdf = """
        %PDF-1.4
        1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj
        2 0 obj<</Type/Pages/Kids[3 0 R]/Count 1>>endobj
        3 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 100 100]/Contents 4 0 R>>endobj
        4 0 obj<</Length 22>>stream
        0 g 30.3 0 40 100 re f
        endstream endobj
        trailer<</Root 1 0 R>>
        %%EOF
        """;

    [Fact]
    public void Draw_InvertsTheColorsWhenAsked()
    {
        var drawing = ImageLoader.LoadRasterBytes(Svg("""width="48" height="24" """), "drawing.svg", ".svg").Drawing!;

        var plain = Pixels(drawing.Draw(96, invertColors: false));
        var inverted = Pixels(drawing.Draw(96, invertColors: true));

        Assert.Equal((255, 255, 255, 255), (plain[0], plain[1], plain[2], plain[3]));
        Assert.Equal((0, 0, 0, 255), (inverted[0], inverted[1], inverted[2], inverted[3]));
    }

    [Fact]
    public async Task DrawAsync_CancelledBeforeItsTurn_LeavesRoomForTheNext()
    {
        var drawing = ImageLoader.LoadRasterBytes(Svg("""width="48" height="24" """), "drawing.svg", ".svg").Drawing!;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => drawing.DrawAsync(96, invertColors: false, new CancellationToken(canceled: true)));

        var drawn = await drawing.DrawAsync(96, invertColors: false, TestContext.Current.CancellationToken);
        Assert.Equal(96, drawn.PixelWidth);
    }

    [Fact]
    public void Read_DamagedSvgz_FailsLikeAnyDamagedPicture()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "torn.svgz");
        var bytes = Compress(Svg("""width="48" height="24" """));
        // The gzip header stays, the data behind it doesn't unpack.
        Array.Fill(bytes, (byte)0xFF, 12, bytes.Length - 12);
        File.WriteAllBytes(path, bytes);

        Assert.ThrowsAny<ImageMagick.MagickException>(() => MagickSafeReader.Read(path).Dispose());
    }

    private static byte[] Svg(string size)
        => Encoding.UTF8.GetBytes($"""<svg xmlns="http://www.w3.org/2000/svg" {size}>{Shapes}</svg>""");

    private static byte[] Compress(byte[] bytes)
    {
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionMode.Compress))
            gzip.Write(bytes);
        return compressed.ToArray();
    }

    private static byte[] Pixels(BitmapSource bitmap)
    {
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return pixels;
    }

    // Shrinks the larger picture block by block, then compares it with the small one.
    private static double AverageDifference(BitmapSource small, BitmapSource large, int factor)
    {
        var expected = Pixels(small);
        var actual = Pixels(large);
        double total = 0;
        for (var y = 0; y < small.PixelHeight; y++)
        {
            for (var x = 0; x < small.PixelWidth; x++)
            {
                for (var channel = 0; channel < 4; channel++)
                {
                    var sum = 0;
                    for (var i = 0; i < factor * factor; i++)
                        sum += actual[((y * factor + i / factor) * large.PixelWidth + x * factor + i % factor) * 4 + channel];
                    total += Math.Abs((double)sum / (factor * factor) - expected[(y * small.PixelWidth + x) * 4 + channel]);
                }
            }
        }

        return total / expected.Length;
    }
}
