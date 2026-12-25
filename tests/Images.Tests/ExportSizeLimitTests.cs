using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class ExportSizeLimitTests
{
    [Fact]
    public void SaveCopy_KeepsA12MegapixelJpegUnder1MB_AndWritesNothingWhenItCantFit()
    {
        using var temp = TestDirectory.Create();
        // Gradients with grain, like a photo: the app's policy blocks the plasma: and noise coders.
        const int width = 4000, height = 3000;
        var pixels = new byte[width * height * 4];
        var random = new Random(42);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                var grain = random.Next(-24, 25);
                pixels[i] = (byte)Math.Clamp(x * 255 / width + grain, 0, 255);
                pixels[i + 1] = (byte)Math.Clamp(y * 255 / height + grain, 0, 255);
                pixels[i + 2] = (byte)Math.Clamp((x + y) % 256 + grain, 0, 255);
                pixels[i + 3] = 255;
            }
        }
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        var target = Path.Combine(temp.Path, "upload.jpg");

        var result = ImageExportService.SaveWithC2paHandoff(
            bitmap, sourcePath: null, target, quality: 88, maxWidth: 0, maxHeight: 0,
            planC2paExport: null, maxBytes: 1_000_000);

        var fit = Assert.IsType<ExportSizeFit>(result.SizeFit);
        Assert.True(new FileInfo(target).Length <= 1_000_000, $"{new FileInfo(target).Length} bytes");
        Assert.Equal(fit.Bytes.LongLength, new FileInfo(target).Length);
        Assert.InRange(fit.Quality, 1u, 88u);
        using (var written = new MagickImage(target))
            Assert.Equal((fit.Width, fit.Height), (written.Width, written.Height));

        var tooSmall = Path.Combine(temp.Path, "never.jpg");
        Assert.Throws<ExportSizeLimitException>(() => ImageExportService.SaveWithC2paHandoff(
            bitmap, sourcePath: null, tooSmall, quality: 88, maxWidth: 0, maxHeight: 0,
            planC2paExport: null, maxBytes: 100));
        Assert.Equal(["upload.jpg"], Directory.GetFiles(temp.Path).Select(Path.GetFileName));
    }

    [Fact]
    public void Fit_TakesTheHighestQualityThatFits_AndShrinksOnlyBelowTheFloor()
    {
        using var image = new MagickImage(MagickColors.Gray, 400, 300) { Format = MagickFormat.Jpeg };
        // A stand-in encoder whose size grows with quality and pixel count: 400 x 300 is 120 bytes per quality step.
        byte[] Encode(IMagickImage<float> picture, uint quality) => new byte[picture.Width * picture.Height * quality / 1000];

        var byQuality = ExportSizeLimit.Fit(image, 88, 6_000, Encode)!;
        Assert.Equal((50u, 400u, 300u), (byQuality.Quality, byQuality.Width, byQuality.Height));

        var unchanged = ExportSizeLimit.Fit(image, 88, 20_000, Encode)!;
        Assert.Equal(88u, unchanged.Quality);

        var shrunk = ExportSizeLimit.Fit(image, 88, 3_000, Encode)!;
        Assert.True(shrunk.Width < 400 && shrunk.Height < 300);
        Assert.True(shrunk.Bytes.LongLength <= 3_000);
        Assert.InRange(shrunk.Quality, ExportSizeLimit.QualityFloor, 88u);
    }

    [Theory]
    [InlineData("1 MB", 1_000_000L)]
    [InlineData("1.5mb", 1_500_000L)]
    [InlineData("500 KB", 500_000L)]
    [InlineData("500", 500_000L)]
    [InlineData("", 0L)]
    public void TryParse_ReadsDecimalSizes(string text, long expected)
    {
        Assert.True(ExportSizeLimit.TryParse(text, out var bytes));
        Assert.Equal(expected, bytes);
        Assert.False(ExportSizeLimit.TryParse("about a meg", out _));
    }
}
