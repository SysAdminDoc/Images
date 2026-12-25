using System.IO;
using System.Globalization;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class GmicRuntimeTests
{
    [Fact]
    public void BuildArguments_PassesOnlyInvariantNumbers_ShrinksPixelSizesForPreviews_AndKeepsSixteenBits()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            var painting = GmicRuntime.Filters.Single(filter => filter.Id == "painting");
            Assert.Equal(
                ["-v", "-1", "network", "-1", "input.png", "kuwahara", "7", "cut", "0,255", "o", "output.png,uchar"],
                GmicRuntime.BuildArguments(painting, [7], 1, sixteenBit: false));
            // A quarter-size preview gets a quarter of the brush, and never less than one pixel.
            Assert.Equal("2", GmicRuntime.BuildArguments(painting, [7], 0.25, false)[6]);
            Assert.Equal("1", GmicRuntime.BuildArguments(painting, [3], 0.1, false)[6]);

            var denoise = GmicRuntime.Filters.Single(filter => filter.Id == "denoise");
            Assert.Equal(
                ["-v", "-1", "network", "-1", "input.png", "div", "257", "denoise", "1.5,8", "mul", "257", "cut", "0,65535", "o", "output.png,ushort"],
                GmicRuntime.BuildArguments(denoise, [3, 8], 0.5, sixteenBit: true));

            // A value past the slider's end is held at the end, and a missing value is refused.
            var glow = GmicRuntime.Filters.Single(filter => filter.Id == "glow");
            Assert.Equal("5%", GmicRuntime.BuildArguments(glow, [99], 1, false)[6]);
            Assert.Throws<ArgumentException>(() => GmicRuntime.BuildArguments(denoise, [3], 1, false));

            var oldPhoto = GmicRuntime.Filters.Single(filter => filter.Id == "old-photo");
            Assert.Equal(["-v", "-1", "network", "-1", "input.png", "old_photo", "cut", "0,255", "o", "output.png,uchar"], GmicRuntime.BuildArguments(oldPhoto, [], 1, false));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Run_AppliesEveryCuratedFilterOffline_WithTheRealProgram()
    {
        var gmic = Environment.GetEnvironmentVariable("IMAGES_TEST_GMIC");
        if (string.IsNullOrWhiteSpace(gmic) || !File.Exists(gmic))
            Assert.Skip("Set IMAGES_TEST_GMIC to a G'MIC 4.1.1 gmic.exe to run the filters for real.");

        using var temp = TestDirectory.Create();
        GmicRuntime.StageDirectory = Path.Combine(temp.Path, "stage");
        GmicRuntime.RunDirectory = Path.Combine(temp.Path, "runs");
        Directory.CreateDirectory(GmicRuntime.StageDirectory);
        Directory.CreateDirectory(GmicRuntime.RunDirectory);
        try
        {
            var token = TestContext.Current.CancellationToken;
            Assert.Equal(GmicRuntime.TestedVersion, GmicRuntime.ProbeVersion(gmic, token));

            var input = Path.Combine(temp.Path, "input.png");
            // A gradient: on a flat picture some filters give all black, which G'MIC writes as 8-bit.
            using (var image = ImageExportService.PrepareBase(ExportEncoderIntegrationTests.Bitmap(64, 48), null, 0, 0, out _))
            {
                image.Depth = 16;
                image.Settings.SetDefine(MagickFormat.Png, "bit-depth", "16");
                image.Settings.SetDefine(MagickFormat.Png, "color-type", "2");
                image.Write(input, MagickFormat.Png);
            }

            Assert.True(GmicRuntime.IsSixteenBitPng(input));

            foreach (var filter in GmicRuntime.Filters)
            {
                var output = Path.Combine(temp.Path, filter.Id + ".png");
                var result = GmicRuntime.Run(gmic, filter, filter.Defaults(), input, output, 1, TimeSpan.FromMinutes(1), token);

                Assert.True(result.Status == GmicRunStatus.Done, filter.Id + ": " + result.Status + " " + result.Message);
                using var made = MagickSafeReader.Read(output);
                Assert.Equal((64u, 48u), (made.Width, made.Height));
                Assert.True(GmicRuntime.IsSixteenBitPng(output), filter.Id + " lost the 16-bit depth");
            }

            // Every run folder is gone, and the user's program was copied, not run in place.
            Assert.Empty(Directory.EnumerateFileSystemEntries(GmicRuntime.RunDirectory));
            Assert.Single(Directory.EnumerateDirectories(GmicRuntime.StageDirectory));

            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() =>
                GmicRuntime.Run(gmic, GmicRuntime.Filters[0], GmicRuntime.Filters[0].Defaults(), input, Path.Combine(temp.Path, "canceled.png"), 1, TimeSpan.FromMinutes(1), canceled.Token));
            Assert.False(File.Exists(Path.Combine(temp.Path, "canceled.png")));
        }
        finally
        {
            GmicRuntime.StageDirectory = null;
            GmicRuntime.RunDirectory = null;
        }
    }
}
