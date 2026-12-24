using System.Diagnostics;
using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class PerceptualScoreServiceTests
{
    [Fact]
    public void Parse_ReadsTheNumberEachToolPrints()
    {
        Assert.Equal(83.00614609, PerceptualScoreService.ParseSsimulacra2("83.00614609\n"));
        Assert.Equal(5.4711527824, PerceptualScoreService.ParseButteraugli("5.4711527824\n3-norm: 1.440463\n"));
        Assert.Null(PerceptualScoreService.ParseButteraugli("Could not load image\n"));
        Assert.Null(PerceptualScoreService.ParseSsimulacra2(null));
    }

    [Fact]
    public void BuildPreview_WritesAScorePairOnlyWhenScoringIsAvailable()
    {
        var source = WpfBitmap(64, 48);
        var request = new ExportPreviewRequest(".jpg", 60);

        var off = new ExportPreviewService(null, inspectEncoder: null, encoderRunner: null, scoringAvailable: () => false)
            .BuildPreview(source, null, request);
        Assert.Null(off.ScorePair);

        var on = new ExportPreviewService(null, inspectEncoder: null, encoderRunner: null, scoringAvailable: () => true)
            .BuildPreview(source, null, request);
        Assert.NotNull(on.ScorePair);
        Assert.True(on.ScorePair!.IsComplete);
        Assert.False(on.ScorePair.Cropped);
        var folder = on.ScorePair.Folder;
        on.ScorePair.Dispose();
        Assert.False(Directory.Exists(folder));
    }

    // Set IMAGES_TEST_JXL_TOOLS to a folder holding the pinned ssimulacra2.exe and butteraugli_main.exe.
    [Fact]
    public void Score_RatesIdenticalPicturesPerfectAndCropsLargeOnes()
    {
        var tools = Environment.GetEnvironmentVariable("IMAGES_TEST_JXL_TOOLS");
        if (string.IsNullOrWhiteSpace(tools) || !File.Exists(Path.Combine(tools, "ssimulacra2.exe")))
            Assert.Skip("Set IMAGES_TEST_JXL_TOOLS to a folder with the pinned libjxl 0.13.0 ssimulacra2.exe and butteraugli_main.exe.");

        using var temp = TestDirectory.Create();
        var encoders = Directory.CreateDirectory(Path.Combine(temp.Path, "Codecs", "Encoders")).FullName;
        foreach (var exe in new[] { "ssimulacra2.exe", "butteraugli_main.exe" })
            File.Copy(Path.Combine(tools, exe), Path.Combine(encoders, exe));
        Assert.True(PerceptualScoreService.IsAvailable(temp.Path));
        Assert.False(PerceptualScoreService.IsAvailable(Path.Combine(temp.Path, "empty")));

        using (var small = Noise(640, 480))
        using (var pair = PerceptualScoreService.StartPair(small.Width, small.Height))
        {
            pair.WriteReference(small);
            pair.WriteEncoded(small);
            var same = PerceptualScoreService.Score(pair, CancellationToken.None, temp.Path);
            Assert.Equal(new PerceptualScores(100, 0, Cropped: false), same);
        }

        using var large = Noise(4000, 3000);
        using var jpeg = new MagickImage(large.ToByteArray(MagickFormat.Jpeg));
        using var bigPair = PerceptualScoreService.StartPair(large.Width, large.Height);
        bigPair.WriteReference(large);
        bigPair.WriteEncoded(jpeg);
        var clock = Stopwatch.StartNew();
        var scores = PerceptualScoreService.Score(bigPair, CancellationToken.None, temp.Path);
        TestContext.Current.SendDiagnosticMessage($"12 MP pair scored in {clock.ElapsedMilliseconds} ms: {scores}");

        Assert.True(scores.Cropped);
        Assert.InRange(scores.Ssimulacra2!.Value, 0, 99.9);
        Assert.InRange(scores.Butteraugli!.Value, 0.01, 100);
    }

    private static MagickImage Noise(uint width, uint height)
    {
        var image = new MagickImage(MagickColors.SlateGray, width, height);
        image.AddNoise(NoiseType.Gaussian);
        image.Quality = 50;
        return image;
    }

    private static System.Windows.Media.Imaging.BitmapSource WpfBitmap(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = (byte)(i % 251);
            pixels[i + 1] = (byte)(i % 127);
            pixels[i + 2] = (byte)(i % 61);
            pixels[i + 3] = 255;
        }
        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(
            width, height, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }
}
