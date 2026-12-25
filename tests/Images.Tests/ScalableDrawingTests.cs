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
