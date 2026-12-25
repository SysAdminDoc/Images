using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class SoftProofServiceTests
{
    // V140-131: the proof is the conversion ImageMagick's own -profile chain makes, to sRGB within one level.
    [Fact]
    public void Proof_WithACmykProfile_MatchesImageMagicksProfileChain_WithinOneLevel()
    {
        using var temp = TestDirectory.Create();
        var profilePath = Path.Combine(temp.Path, "swop.icc");
        File.WriteAllBytes(profilePath, ColorProfiles.USWebCoatedSWOP.ToByteArray());
        var proof = SoftProofService.Load(profilePath, SoftProofIntent.Perceptual, blackPointCompensation: true, gamutWarning: false, displayProfile: null, out var reason);
        Assert.True(proof is not null, reason);
        var (width, height, pixels) = Swatches();

        var proofed = SoftProofService.Proof(Bitmap(width, height, pixels), proof!, Colors.Black, TestContext.Current.CancellationToken);

        CodecRuntime.Configure();
        using var reference = new MagickImage(pixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.BGRA));
        reference.Alpha(AlphaAction.Off);
        reference.SetProfile(ColorProfiles.SRGB);
        reference.RenderingIntent = RenderingIntent.Perceptual;
        reference.BlackPointCompensation = true;
        reference.SetProfile(ColorProfiles.USWebCoatedSWOP);
        reference.RenderingIntent = RenderingIntent.Relative;
        reference.BlackPointCompensation = false;
        reference.SetProfile(ColorProfiles.SRGB);
        using var referencePixels = reference.GetPixels();
        var expected = referencePixels.ToByteArray(PixelMapping.BGR)!;
        var actual = BgraOf(proofed);
        Assert.Equal((width, height), (proofed.PixelWidth, proofed.PixelHeight));
        var worst = 0;
        for (int i = 0, j = 0; i < expected.Length; i += 3, j += 4)
        for (var c = 0; c < 3; c++)
            worst = Math.Max(worst, Math.Abs(expected[i + c] - actual[j + c]));
        Assert.True(worst <= 1, $"The proof is {worst}/255 off ImageMagick's.");
        Assert.NotEqual(pixels, actual);
    }

    [Fact]
    public void GamutWarning_PaintsColorsAPressCantPrint_AndLeavesPrintableOnes()
    {
        using var temp = TestDirectory.Create();
        var profilePath = Path.Combine(temp.Path, "fogra39.icc");
        File.WriteAllBytes(profilePath, ColorProfiles.CoatedFOGRA39.ToByteArray());
        var proof = SoftProofService.Load(profilePath, SoftProofIntent.RelativeColorimetric, blackPointCompensation: true, gamutWarning: true, displayProfile: null, out var reason);
        Assert.True(proof is not null, reason);
        // sRGB's pure blue and green lie outside every offset press gamut; gray, a skin tone and a
        // muted slate blue lie well inside it.
        (byte R, byte G, byte B)[] outside = [(0, 0, 255), (0, 255, 0)];
        (byte R, byte G, byte B)[] inside = [(128, 128, 128), (200, 160, 130), (90, 110, 140)];
        var colors = outside.Concat(inside).ToArray();
        var pixels = new byte[colors.Length * 4];
        for (var i = 0; i < colors.Length; i++)
            (pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2], pixels[i * 4 + 3]) = (colors[i].B, colors[i].G, colors[i].R, 255);
        var warning = Color.FromRgb(1, 2, 3);

        var shown = BgraOf(SoftProofService.Proof(Bitmap(colors.Length, 1, pixels), proof!, warning, TestContext.Current.CancellationToken));

        for (var i = 0; i < colors.Length; i++)
        {
            var painted = (shown[i * 4 + 2], shown[i * 4 + 1], shown[i * 4]) == (warning.R, warning.G, warning.B);
            Assert.True(painted == i < outside.Length, $"Color {colors[i]} was {(painted ? "" : "not ")}marked.");
        }
    }

    // Every 32nd level of red, green and blue, plus white and black.
    private static (int Width, int Height, byte[] Pixels) Swatches()
    {
        var levels = Enumerable.Range(0, 9).Select(i => (byte)Math.Min(255, i * 32)).ToArray();
        var width = levels.Length * levels.Length;
        var height = levels.Length;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var at = (y * width + x) * 4;
            pixels[at] = levels[x % levels.Length];
            pixels[at + 1] = levels[x / levels.Length];
            pixels[at + 2] = levels[y];
            pixels[at + 3] = 255;
        }

        return (width, height, pixels);
    }

    private static BitmapSource Bitmap(int width, int height, byte[] bgra)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgra, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static byte[] BgraOf(BitmapSource bitmap)
    {
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return pixels;
    }
}
