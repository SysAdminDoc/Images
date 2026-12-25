using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using ImageMagick;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

public sealed class RawDevelopServiceTests
{
    [Fact]
    public void Plan_RoundTripsThroughTheEditStackWithItsVersion()
    {
        var plan = new RawDevelopPlan(RawWhiteBalance.Auto, 35, -12, -1.25, -60, 40, 30, -20, 15);

        var parameters = plan.ToEditParameters();
        var parsed = ImageAdjustmentService.DevelopFromParameters(parameters);

        Assert.Equal("2", parameters["version"]);
        Assert.Equal("auto", parameters["whiteBalance"]);
        Assert.Equal("0.25:0.325;0.5:0.45;0.75:0.7875", parameters["curve"]);
        Assert.Equal(plan, parsed);
        Assert.False(parsed.IsIdentity);
        Assert.True(RawDevelopPlan.Default.IsIdentity);

        // A version 1 step has no curve and reads as before.
        var versionOne = new Dictionary<string, string>(parameters, StringComparer.OrdinalIgnoreCase) { ["version"] = "1" };
        versionOne.Remove("curve");
        Assert.Equal(plan with { CurveDarks = 0, CurveMidtones = 0, CurveLights = 0 }, ImageAdjustmentService.DevelopFromParameters(versionOne));
    }

    [Fact]
    public void Plan_FromParameters_ClampsRangesAndReadsALaterVersion()
    {
        var parsed = ImageAdjustmentService.DevelopFromParameters(new Dictionary<string, string>
        {
            ["version"] = "7",
            ["whiteBalance"] = "tungsten",
            ["temperature"] = "400",
            ["tint"] = "-400",
            ["exposure"] = "9",
            ["highlights"] = "-250",
            ["lensProfile"] = "a later slice"
        });

        Assert.Equal(new RawDevelopPlan(RawWhiteBalance.AsShot, 100, -100, 3, -100, 0), parsed);
    }

    [Fact]
    public void WhiteBalanceGains_AreNeutralAtZeroAndKeepTheBrightnessOfWhite()
    {
        var neutral = ImageAdjustmentService.WhiteBalanceGains(0, 0);
        Assert.Equal(1, neutral.Red, 6);
        Assert.Equal(1, neutral.Green, 6);
        Assert.Equal(1, neutral.Blue, 6);

        var warm = ImageAdjustmentService.WhiteBalanceGains(60, 0);
        var cool = ImageAdjustmentService.WhiteBalanceGains(-60, 0);
        var magenta = ImageAdjustmentService.WhiteBalanceGains(0, 80);
        Assert.True(warm.Red > warm.Blue * 1.2);
        Assert.True(cool.Blue > cool.Red * 1.2);
        Assert.True(magenta.Green < magenta.Red && magenta.Green < magenta.Blue);
        foreach (var (red, green, blue) in new[] { warm, cool, magenta, ImageAdjustmentService.WhiteBalanceGains(-100, 100) })
        {
            Assert.Equal(1, 0.2126 * red + 0.7152 * green + 0.0722 * blue, 6);
            Assert.True(red > 0 && green > 0 && blue > 0);
        }
    }

    [Fact]
    public void Tone_ExposureCountsStopsInLinearLight()
    {
        foreach (var (exposure, factor) in new[] { (1.0, 2.0), (-3.0, 0.125), (3.0, 8.0) })
        {
            var tone = new RawDevelopTone(RawDevelopPlan.Default with { Exposure = exposure }, baselineGain: 1);
            float red = 0.1f, green = 0.05f, blue = 0.02f;

            tone.Apply(ref red, ref green, ref blue);

            Assert.Equal(0.1 * factor, red, 5);
            Assert.Equal(0.05 * factor, green, 5);
            Assert.Equal(0.02 * factor, blue, 5);
        }
    }

    [Theory]
    [InlineData(-100, 100)]
    [InlineData(100, -100)]
    [InlineData(-100, -100)]
    [InlineData(100, 100)]
    public void Tone_HighlightsAndShadowsKeepTheOrderOfBrightnessAndTheColour(double highlights, double shadows)
    {
        var tone = new RawDevelopTone(RawDevelopPlan.Default with { Highlights = highlights, Shadows = shadows }, baselineGain: 1);
        var previous = 0.0;
        for (var stops = -12.0; stops <= 4; stops += 0.01)
        {
            var level = (float)Math.Pow(2, stops);
            float red = level, green = level, blue = level;
            tone.Apply(ref red, ref green, ref blue);
            Assert.True(green > previous, $"brightness fell at {stops:0.00} stops");
            previous = green;
        }

        float r = 0.4f, g = 0.2f, b = 0.1f;
        tone.Apply(ref r, ref g, ref b);
        Assert.Equal(2, r / g, 4);
        Assert.Equal(2, g / b, 4);
    }

    [Fact]
    public void Tone_HighlightsBringBackDetailAboveWhiteAndShadowsLiftTheDark()
    {
        float Brightness(RawDevelopPlan plan, float level)
        {
            float red = level, green = level, blue = level;
            new RawDevelopTone(plan, baselineGain: 1).Apply(ref red, ref green, ref blue);
            return green;
        }

        var recover = RawDevelopPlan.Default with { Highlights = -100 };
        var lift = RawDevelopPlan.Default with { Shadows = 100 };

        Assert.True(Brightness(recover, 1.5f) < 0.9f);
        Assert.True(Brightness(recover, 2f) < 1f);
        Assert.InRange(Brightness(recover, 0.18f) / 0.18f, 0.85, 1);
        Assert.True(Brightness(lift, 0.01f) > 0.02f);
        Assert.InRange(Brightness(lift, 0.18f) / 0.18f, 1, 1.35);
        Assert.InRange(Brightness(lift, 1f), 1, 1.02);
    }

    [Fact]
    public void LibRawCurve_IsBt709AndDecodeUndoesEncode()
    {
        Assert.Equal(0.018054, LibRawCurve.Decode(0.081243), 5);
        Assert.Equal(1, LibRawCurve.Encode(1), 9);
        Assert.Equal(0.081243, LibRawCurve.Encode(0.018054), 5);
        Assert.Equal(0, LibRawCurve.Encode(0), 9);
        for (var linear = 0.0; linear <= 1; linear += 0.001)
            Assert.Equal(linear, LibRawCurve.Decode(LibRawCurve.Encode(linear)), 9);
    }

    [Fact]
    public void BaselineGain_BrightensTheBrightestOnePercentToWhiteLikeLibRaw()
    {
        var histogram = new int[3 * 8192];
        histogram[4096] = 1000;
        histogram[8192 + 2048] = 1000;
        histogram[2 * 8192 + 1024] = 1000;
        Assert.Equal(2, RawDevelopService.BaselineGain(histogram, 1000), 9);

        histogram[8191] = 20;
        Assert.Equal(8192 / 8191.0, RawDevelopService.BaselineGain(histogram, 1000), 9);
    }

    [Fact]
    public void SetDevelopStep_StoresOneVersionedStepFirstAndNeverWritesTheRaw()
    {
        using var temp = TestDirectory.Create();
        var raw = WriteSyntheticRaw(temp.Path);
        var before = SHA256.HashData(File.ReadAllBytes(raw));
        var service = new NonDestructiveEditService();
        Assert.True(service.AppendOperation(raw, "crop", new Dictionary<string, string> { ["width"] = "64", ["height"] = "48" }).Success);

        Assert.True(service.SetDevelopStep(raw, RawDevelopPlan.Default with { Exposure = 1 }).Success);
        var result = service.SetDevelopStep(raw, new RawDevelopPlan(RawWhiteBalance.Auto, 20, 0, -0.5, 0, 0));

        Assert.True(result.Success, result.Message);
        var operations = service.LoadSnapshot(raw).Operations;
        Assert.Equal(["develop", "crop"], operations.Select(operation => operation.Kind));
        Assert.Equal("2", operations[0].Parameters["version"]);
        Assert.Equal("auto", operations[0].Parameters["whiteBalance"]);
        Assert.Equal("-0.5", operations[0].Parameters["exposure"]);
        Assert.Equal(new RawDevelopPlan(RawWhiteBalance.Auto, 20, 0, -0.5, 0, 0), RawDevelopService.FindPlan(operations));
        Assert.True(File.Exists(raw + ".xmp"));
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(raw)));
    }

    [Fact]
    public void SetDevelopStep_NeutralPlanRemovesTheStep()
    {
        using var temp = TestDirectory.Create();
        var raw = WriteSyntheticRaw(temp.Path);
        var service = new NonDestructiveEditService();
        service.SetDevelopStep(raw, RawDevelopPlan.Default with { Shadows = 30 });

        var result = service.SetDevelopStep(raw, RawDevelopPlan.Default);

        Assert.True(result.Success);
        Assert.Empty(service.LoadSnapshot(raw).Operations);
    }

    [Fact]
    public void SetDevelopStep_RefusesFilesThatAreNotRaw()
    {
        using var temp = TestDirectory.Create();
        var png = Path.Combine(temp.Path, "plain.png");
        using (var image = new MagickImage(MagickColors.Gray, 8, 8))
            image.Write(png);

        var result = new NonDestructiveEditService().SetDevelopStep(png, RawDevelopPlan.Default with { Exposure = 1 });

        Assert.False(result.Success);
        Assert.False(File.Exists(png + ".xmp"));
    }

    [Fact]
    public void AppendOperation_DevelopReplacesInsteadOfStacking()
    {
        using var temp = TestDirectory.Create();
        var raw = WriteSyntheticRaw(temp.Path);
        var service = new NonDestructiveEditService();

        service.AppendOperation(raw, "develop", (RawDevelopPlan.Default with { Exposure = 1 }).ToEditParameters());
        service.AppendOperation(raw, "develop", (RawDevelopPlan.Default with { Exposure = 2 }).ToEditParameters());

        var operation = Assert.Single(service.LoadSnapshot(raw).Operations);
        Assert.Equal("2", operation.Parameters["exposure"]);
    }

    [Fact]
    public void ApplyOperations_LeavesTheDevelopStepToTheRawDecode()
    {
        using var image = new MagickImage(MagickColors.SteelBlue, 4, 4);
        var before = image.GetPixels().ToArray();
        var develop = new EditOperation("d", "develop", DateTimeOffset.UtcNow, true, (RawDevelopPlan.Default with { Exposure = 2 }).ToEditParameters());

        NonDestructiveEditService.ApplyOperations(image, [develop]);

        Assert.Equal(before, image.GetPixels().ToArray());
        var bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 1, 2, 3, 255 }, 4);
        Assert.Same(bitmap, ImageExportService.RenderPreview(bitmap, [develop]));
    }

    [Fact]
    public void WithoutADevelopStep_SyntheticRawDecodesExactlyAsBefore()
    {
        using var temp = TestDirectory.Create();
        AssertDecodesAsBefore(WriteSyntheticRaw(temp.Path));
    }

    [Theory]
    [InlineData("canon")]
    [InlineData("nikon")]
    [InlineData("sony")]
    public void WithoutADevelopStep_CameraRawDecodesExactlyAsBefore(string maker)
        => AssertDecodesAsBefore(RawSamples.PathOrSkip(maker));

    [Fact]
    public void WithoutADevelopStep_CorpusDngDecodesExactlyAsBefore()
        => AssertDecodesAsBefore(Path.Combine(AppContext.BaseDirectory, "Fixtures", "codec-corpus", "IMG_1361.dng"));

    [Theory]
    [InlineData("canon")]
    [InlineData("nikon")]
    [InlineData("sony")]
    public void NeutralDevelop_LooksLikeTodaysDecode(string maker)
    {
        var path = RawSamples.PathOrSkip(maker);
        using var today = MagickSafeReader.Read(path);
        using var developed = RawDevelopService.ReadDeveloped(path, RawDevelopPlan.Default);

        Assert.NotNull(developed);
        Assert.Equal((today.Width, today.Height), (developed.Width, developed.Height));
        Assert.Equal(16u, developed.Depth);
        var (mean, worst) = Difference(today, developed);
        Assert.True(mean < 0.0002, $"mean difference {mean:P4}");
        Assert.True(worst < 0.0005, $"99.9th percentile difference {worst:P4}");
    }

    [Theory]
    [InlineData("canon")]
    [InlineData("sony")]
    public void LowerExposure_BringsBackHighlightsTodaysDecodeClips(string maker)
    {
        var path = RawSamples.PathOrSkip(maker);
        using var today = MagickSafeReader.Read(path);
        using var developed = RawDevelopService.ReadDeveloped(path, RawDevelopPlan.Default with { Exposure = -1 });

        var clipped = today.GetPixels().ToArray()!;
        var recovered = developed!.GetPixels().ToArray()!;
        var levels = new HashSet<float>();
        var stillWhite = 0;
        var white = 0;
        for (var i = 0; i < clipped.Length; i++)
        {
            if (clipped[i] < 65535)
                continue;

            white++;
            levels.Add(recovered[i]);
            if (recovered[i] >= 65535)
                stillWhite++;
        }

        Assert.True(white > 1000, $"only {white} clipped values");
        Assert.True(levels.Count > 200, $"{levels.Count} levels where today's decode is white");
        Assert.True(stillWhite < white / 10, $"{stillWhite} of {white} still white");
    }

    [Theory]
    [InlineData("canon")]
    [InlineData("nikon")]
    [InlineData("sony")]
    public void Preview_WhiteBalanceAndTemperatureChangeTheColour(string maker)
    {
        var path = RawSamples.PathOrSkip(maker);
        RawDevelopService.ClearCache();

        var asShot = Means(RawDevelopService.RenderPreview(path, RawDevelopPlan.Default, 400));
        var auto = Means(RawDevelopService.RenderPreview(path, RawDevelopPlan.Default with { WhiteBalance = RawWhiteBalance.Auto }, 400));
        var warm = Means(RawDevelopService.RenderPreview(path, RawDevelopPlan.Default with { Temperature = 60 }, 400));
        var brighter = Means(RawDevelopService.RenderPreview(path, RawDevelopPlan.Default with { Exposure = 1 }, 400));

        Assert.True(Distance(asShot, auto) > 2, $"auto white balance changed the colour by {Distance(asShot, auto):0.0}");
        Assert.True(warm.Red - warm.Blue > asShot.Red - asShot.Blue + 5);
        Assert.True(brighter.Green > asShot.Green + 10);
    }

    [Fact]
    public void Preview_MatchesTheExportedPicture()
    {
        using var temp = TestDirectory.Create();
        var raw = WriteSyntheticRaw(temp.Path, width: 256, height: 192);
        var plan = new RawDevelopPlan(RawWhiteBalance.AsShot, 30, 10, 0.7, -40, 25);

        var preview = Means(RawDevelopService.RenderPreview(raw, plan, 128));
        using var developed = RawDevelopService.ReadDeveloped(raw, plan)!;
        developed.Resize(128, 96);
        var export = Means(ImageLoader.MagickToBitmap(developed));

        Assert.True(Distance(preview, export) < 1, $"preview {preview} export {export}");
    }

    [Fact]
    public void Curve_ChangesThePreviewAndTheExportTheSameWay()
    {
        using var temp = TestDirectory.Create();
        var raw = WriteSyntheticRaw(temp.Path, width: 256, height: 192);
        var flat = RawDevelopPlan.Default with { Exposure = 0.3 };
        var curved = flat with { CurveDarks = 60, CurveMidtones = 40, CurveLights = 20 };

        var before = Means(RawDevelopService.RenderPreview(raw, flat, 128));
        var preview = Means(RawDevelopService.RenderPreview(raw, curved, 128));
        using var developed = RawDevelopService.ReadDeveloped(raw, curved)!;
        developed.Resize(128, 96);
        var export = Means(ImageLoader.MagickToBitmap(developed));

        Assert.True(preview.Green > before.Green + 5, $"curved {preview} flat {before}");
        Assert.True(Distance(preview, export) < 1, $"preview {preview} export {export}");
    }

    [Fact]
    public void Curve_KeepsTheOrderOfBrightnessAndLeavesDetailAboveWhite()
    {
        var tone = new RawDevelopTone(RawDevelopPlan.Default with { CurveDarks = 100, CurveMidtones = -100, CurveLights = 100 }, 1);
        var last = 0f;
        for (var input = 0.001f; input < 1.5f; input += 0.001f)
        {
            float red = input, green = input, blue = input;
            tone.Apply(ref red, ref green, ref blue);
            Assert.True(red >= last, $"{input}: {red} after {last}");
            Assert.Equal(red, blue);
            if (input >= 1)
                Assert.Equal(input, red, 5);
            last = red;
        }
    }

    [Fact]
    public void Export_DevelopedRawIsA16BitTiffFromTheRawData()
    {
        using var temp = TestDirectory.Create();
        var raw = WriteSyntheticRaw(temp.Path, width: 320, height: 240);
        var before = SHA256.HashData(File.ReadAllBytes(raw));
        var service = new NonDestructiveEditService();
        var plain = Path.Combine(temp.Path, "plain.tif");
        Assert.True(service.Export(raw, plain).Success);
        service.SetDevelopStep(raw, RawDevelopPlan.Default with { Exposure = 1 });

        var result = service.Export(raw, Path.Combine(temp.Path, "developed.tif"));

        Assert.True(result.Success, result.Message);
        using var exported = new MagickImage(result.OutputPath);
        using var unedited = new MagickImage(plain);
        Assert.Equal(MagickFormat.Tiff, exported.Format);
        Assert.Equal(16u, exported.Depth);
        Assert.Equal((320u, 240u), (exported.Width, exported.Height));
        var pixels = exported.GetPixels().ToArray()!;
        Assert.True(pixels.Distinct().Count() > 256);
        Assert.True(pixels.Average() > unedited.GetPixels().ToArray()!.Average() * 1.15);
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(raw)));
    }

    [Theory]
    [InlineData("canon")]
    [InlineData("nikon")]
    [InlineData("sony")]
    public void Export_CameraRawWithADevelopStepIsA16BitTiff(string maker)
    {
        var sample = RawSamples.PathOrSkip(maker);
        using var temp = TestDirectory.Create();
        var raw = Path.Combine(temp.Path, Path.GetFileName(sample));
        File.Copy(sample, raw);
        var service = new NonDestructiveEditService();
        service.SetDevelopStep(raw, new RawDevelopPlan(RawWhiteBalance.Auto, -20, 5, 0.5, -50, 30));

        var result = service.Export(raw, Path.Combine(temp.Path, "developed.tif"));

        Assert.True(result.Success, result.Message);
        using var header = MagickSafeReader.Ping(sample);
        using var exported = new MagickImage(result.OutputPath);
        Assert.Equal(16u, exported.Depth);
        Assert.Equal(MagickSafeReader.GetUprightSize(header), (exported.Width, exported.Height));
        Assert.Equal(RawSamples.Sha256(maker), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(raw))));
    }

    [Fact]
    public void Develop_IgnoresAJpegWithARawName()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "really-a-jpeg.dng");
        using (var image = new MagickImage(MagickColors.Orange, 40, 30))
            image.Write(path, MagickFormat.Jpeg);
        var service = new NonDestructiveEditService();
        service.SetDevelopStep(path, RawDevelopPlan.Default with { Exposure = 2 });

        Assert.Null(RawDevelopService.ReadDeveloped(path, RawDevelopPlan.Default with { Exposure = 2 }));
        var result = service.Export(path, Path.Combine(temp.Path, "copy.png"));
        Assert.True(result.Success, result.Message);
        using var exported = new MagickImage(result.OutputPath);
        Assert.Equal((40u, 30u), (exported.Width, exported.Height));
    }

    private static void AssertDecodesAsBefore(string path)
    {
        // Today's decode: the RAW read with LibRaw's defaults, turned upright.
        CodecRuntime.Configure();
        var format = Enum.TryParse<MagickFormat>(Path.GetExtension(path)[1..], ignoreCase: true, out var named) ? named : MagickFormat.Dng;
        using var expected = new MagickImage();
        using (var file = File.OpenRead(path))
            expected.Read(file, new MagickReadSettings { Format = format });
        expected.AutoOrient();
        expected.ResetPage();

        using var read = MagickSafeReader.Read(path);
        Assert.Equal(expected.GetPixels().ToArray(), read.GetPixels().ToArray());

        using var temp = TestDirectory.Create();
        var copy = Path.Combine(temp.Path, Path.GetFileName(path));
        File.Copy(path, copy);
        var disabled = new EditOperation("d", "develop", DateTimeOffset.UtcNow, Enabled: false, (RawDevelopPlan.Default with { Exposure = 2 }).ToEditParameters());
        var plain = ImageExportService.Save(copy, Path.Combine(temp.Path, "plain.tif"), []);
        var withDisabledStep = ImageExportService.Save(copy, Path.Combine(temp.Path, "disabled.tif"), [disabled]);
        using var plainImage = new MagickImage(plain);
        using var disabledImage = new MagickImage(withDisabledStep);
        // Read as RGB: an all-black picture is written as a grey TIFF.
        Assert.Equal(Rgb(read), Rgb(plainImage));
        Assert.Equal(Rgb(plainImage), Rgb(disabledImage));
    }

    private static ushort[] Rgb(MagickImage image)
        => image.GetPixels().ToShortArray(PixelMapping.RGB)!;

    private static string WriteSyntheticRaw(string directory, int width = 128, int height = 96)
    {
        var path = Path.Combine(directory, "shot.dng");
        File.WriteAllBytes(path, MagickSafeReaderTests.BuildDngWithPreview(previewSize: 16, rawWidth: width, rawHeight: height));
        return path;
    }

    private static (double Mean, double Worst) Difference(MagickImage left, MagickImage right)
    {
        var a = left.GetPixels().ToArray()!;
        var b = right.GetPixels().ToArray()!;
        var differences = new float[a.Length];
        double total = 0;
        for (var i = 0; i < a.Length; i++)
        {
            differences[i] = Math.Abs(a[i] - b[i]) / 65535f;
            total += differences[i];
        }

        Array.Sort(differences);
        return (total / a.Length, differences[(int)(differences.Length * 0.999)]);
    }

    private static (double Red, double Green, double Blue) Means(BitmapSource bitmap)
    {
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[converted.PixelWidth * converted.PixelHeight * 4];
        converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
        double red = 0, green = 0, blue = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            blue += pixels[i];
            green += pixels[i + 1];
            red += pixels[i + 2];
        }

        var count = pixels.Length / 4;
        return (red / count, green / count, blue / count);
    }

    private static double Distance((double Red, double Green, double Blue) a, (double Red, double Green, double Blue) b)
        => Math.Sqrt(Math.Pow(a.Red - b.Red, 2) + Math.Pow(a.Green - b.Green, 2) + Math.Pow(a.Blue - b.Blue, 2));
}

[Collection("TimingSensitive")]
public sealed class RawDevelopTimingTests
{
    /// <summary>
    /// The adjustments window re-renders a 24 MP RAW from its cached working copy. The first call
    /// demosaics the file and takes several seconds; every slider move after it has to stay under
    /// one second. Set IMAGES_RAW_DEVELOP_TIMINGS to a file path to have the timings written there.
    /// </summary>
    [Fact]
    [Trait("Category", "Performance")]
    public void Preview_OfA24MegapixelRaw_RerendersInUnderASecond()
    {
        using var temp = TestDirectory.Create();
        var raw = Path.Combine(temp.Path, "24mp.dng");
        File.WriteAllBytes(raw, MagickSafeReaderTests.BuildDngWithPreview(previewSize: 16, rawWidth: 6000, rawHeight: 4000));

        AssertRerendersInUnderASecond(raw, "24 MP synthetic DNG");
    }

    /// <summary>
    /// The same limit on a camera's own file: a Canon EOS M50 C-RAW, 24 MP in 14 MB. Skipped when
    /// the sample isn't in the checkout. A re-render uses every core, so the report line says how
    /// busy the PC was just before.
    /// </summary>
    [Fact]
    [Trait("Category", "Performance")]
    public void Preview_OfA24MegapixelCameraRaw_RerendersInUnderASecond()
    {
        var raw = RawSamples.PathOrSkip("canon24");
        Assert.InRange(new FileInfo(raw).Length, 1, 15 * 1024 * 1024);
        using (var sensor = RawDevelopService.ReadDeveloped(raw, RawDevelopPlan.Default))
            Assert.True((long)sensor!.Width * sensor.Height >= 24_000_000, $"{sensor.Width} x {sensor.Height}");

        AssertRerendersInUnderASecond(raw, "24 MP Canon EOS M50 C-RAW");
    }

    private static void AssertRerendersInUnderASecond(string raw, string label)
    {
        RawDevelopService.ClearCache();
        var load = SystemLoad.Measure(TimeSpan.FromMilliseconds(500));

        var clock = Stopwatch.StartNew();
        var first = RawDevelopService.RenderPreview(raw, RawDevelopPlan.Default);
        var firstMs = clock.Elapsed.TotalMilliseconds;
        var rerenders = new List<double>();
        foreach (var plan in new[]
                 {
                     RawDevelopPlan.Default with { Exposure = 1.5 },
                     RawDevelopPlan.Default with { Temperature = 40, Tint = -20 },
                     RawDevelopPlan.Default with { Highlights = -80, Shadows = 60 },
                     new RawDevelopPlan(RawWhiteBalance.AsShot, -30, 10, -2.5, 50, -40),
                     RawDevelopPlan.Default with { Exposure = 3, Highlights = -100 }
                 })
        {
            clock.Restart();
            RawDevelopService.RenderPreview(raw, plan);
            rerenders.Add(clock.Elapsed.TotalMilliseconds);
        }

        if (Environment.GetEnvironmentVariable("IMAGES_RAW_DEVELOP_TIMINGS") is { Length: > 0 } report)
        {
            File.AppendAllText(report,
                $"{DateTimeOffset.Now:O} {label} preview {first.PixelWidth}x{first.PixelHeight}: first {firstMs:0} ms, " +
                $"re-render min {rerenders.Min():0.0} ms, max {rerenders.Max():0.0} ms ({string.Join(", ", rerenders.Select(ms => ms.ToString("0.0")))}), " +
                $"PC {load:P0} busy on {Environment.ProcessorCount} cores before the run{Environment.NewLine}");
        }

        Assert.True(Math.Max(first.PixelWidth, first.PixelHeight) <= RawDevelopService.DefaultPreviewEdge);
        Assert.True(rerenders.Min() < 1000, $"fastest re-render took {rerenders.Min():0} ms with the PC {load:P0} busy");
    }

    /// <summary>How busy all cores were over a short while, from the system's own idle time.</summary>
    private static class SystemLoad
    {
        public static double Measure(TimeSpan window)
        {
            var before = Read();
            Thread.Sleep(window);
            var after = Read();
            // Kernel time includes idle time.
            var total = (after.Kernel - before.Kernel) + (after.User - before.User);
            return total <= 0 ? 0 : Math.Clamp(1 - (double)(after.Idle - before.Idle) / total, 0, 1);
        }

        private static (long Idle, long Kernel, long User) Read()
            => GetSystemTimes(out var idle, out var kernel, out var user) ? (idle, kernel, user) : (0, 0, 0);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);
    }
}

/// <summary>The develop controls of the adjustments window, read from its XAML without opening it.</summary>
public sealed class RawDevelopWindowXamlTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Theory]
    [InlineData("Temperature")]
    [InlineData("Tint")]
    [InlineData("Exposure")]
    [InlineData("Highlights")]
    [InlineData("Shadows")]
    public void DevelopSlider_SpansWhatTheDevelopStepKeepsAndIsNamed(string control)
    {
        var slider = Named($"{control}Slider");
        var lowest = ImageAdjustmentService.Normalize(new RawDevelopPlan(RawWhiteBalance.AsShot, -1e6, -1e6, -1e6, -1e6, -1e6));
        var highest = ImageAdjustmentService.Normalize(new RawDevelopPlan(RawWhiteBalance.AsShot, 1e6, 1e6, 1e6, 1e6, 1e6));

        Assert.Equal(Setting(lowest, control), Number(slider, "Minimum"));
        Assert.Equal(Setting(highest, control), Number(slider, "Maximum"));
        Assert.Equal(0, Setting(RawDevelopPlan.Default, control));
        Assert.Equal("AdjustmentSlider_ValueChanged", (string?)slider.Attribute("ValueChanged"));
        Assert.Equal($"{{x:Static loc:Strings.Adjustments{control}}}", (string?)slider.Attribute("AutomationProperties.Name"));
        Assert.Contains(slider.Ancestors(), element => (string?)element.Attribute(Xaml + "Name") == "DevelopPanel");
        Assert.NotNull(Named($"{control}Text"));
    }

    [Fact]
    public void DevelopPanel_StartsHidden_ComesBeforeLevels_AndSwitchesWhiteBalance()
    {
        var window = Window();
        var panel = Named("DevelopPanel", window);
        var whiteBalance = Named("AutoWhiteBalanceCheckBox", window);
        var levels = window.Descendants().Single(element =>
            (string?)element.Attribute("Text") == "{x:Static loc:Strings.AdjustmentsLevelsHeading}");

        Assert.Equal("Collapsed", (string?)panel.Attribute("Visibility"));
        Assert.True(panel.IsBefore(levels));
        Assert.Contains(whiteBalance.Ancestors(), element => element == panel);
        Assert.Equal("DevelopWhiteBalance_Changed", (string?)whiteBalance.Attribute("Checked"));
        Assert.Equal("DevelopWhiteBalance_Changed", (string?)whiteBalance.Attribute("Unchecked"));
        Assert.Equal("{x:Static loc:Strings.AdjustmentsAutoWhiteBalance}", (string?)whiteBalance.Attribute("AutomationProperties.Name"));
    }

    private static double Setting(RawDevelopPlan plan, string control) => control switch
    {
        "Temperature" => plan.Temperature,
        "Tint" => plan.Tint,
        "Exposure" => plan.Exposure,
        "Highlights" => plan.Highlights,
        "Shadows" => plan.Shadows,
        _ => throw new ArgumentOutOfRangeException(nameof(control), control, null)
    };

    private static double Number(XElement element, string attribute)
        => double.Parse((string)element.Attribute(attribute)!, CultureInfo.InvariantCulture);

    private static XElement Named(string name, XDocument? window = null)
        => (window ?? Window()).Descendants().Single(element => (string?)element.Attribute(Xaml + "Name") == name);

    private static XDocument Window()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Images.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return XDocument.Load(Path.Combine(directory.FullName, "src", "Images", "AdjustmentsWindow.xaml"));
    }
}

/// <summary>The viewer opens a RAW the way its edit stack develops it.</summary>
[Collection("WpfSmoke")]
public sealed class RawDevelopViewerTests
{
    [Fact]
    public void OpenFile_ShowsARawDevelopedOnlyWhenItHasADevelopStep()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var raw = Path.Combine(temp.Path, "shot.dng");
            File.WriteAllBytes(raw, MagickSafeReaderTests.BuildDngWithPreview(previewSize: 16, rawWidth: 160, rawHeight: 120));

            using (var viewModel = new MainViewModel(new SettingsService(Path.Combine(temp.Path, "plain.db"))))
            {
                viewModel.OpenFile(raw);
                Assert.Equal(raw, viewModel.CurrentPath);
                Assert.DoesNotContain("RAW develop", viewModel.DecoderUsed, StringComparison.Ordinal);
            }

            var stored = new NonDestructiveEditService().SetDevelopStep(raw, RawDevelopPlan.Default with { Exposure = -1 });
            Assert.True(stored.Success, stored.Message);

            using (var viewModel = new MainViewModel(new SettingsService(Path.Combine(temp.Path, "developed.db"))))
            {
                viewModel.OpenFile(raw);
                Assert.Contains("RAW develop (exposure -1", viewModel.DecoderUsed, StringComparison.Ordinal);
                Assert.Equal((160, 120), (viewModel.PixelWidth, viewModel.PixelHeight));
            }
        });
    }

    // Apply in Adjustments used to save the step and show a toast, and the picture on screen stayed
    // as it was until the file was opened again.
    [Fact]
    public void ApplyingADevelop_ShowsItWithoutOpeningTheFileAgain()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var raw = Path.Combine(temp.Path, "shot.dng");
            File.WriteAllBytes(raw, MagickSafeReaderTests.BuildDngWithPreview(previewSize: 16, rawWidth: 160, rawHeight: 120));
            using var viewModel = new MainViewModel(new SettingsService(Path.Combine(temp.Path, "settings.db")));
            viewModel.OpenFile(raw);
            Assert.DoesNotContain("RAW develop", viewModel.DecoderUsed, StringComparison.Ordinal);

            viewModel.ApplyRawDevelop(raw, RawDevelopPlan.Default with { Exposure = -1 });

            PumpUntil(() => viewModel.DecoderUsed?.Contains("RAW develop (exposure -1", StringComparison.Ordinal) == true, timeoutSeconds: 30);
            Assert.Equal(raw, viewModel.CurrentPath);
            Assert.Equal((160, 120), (viewModel.PixelWidth, viewModel.PixelHeight));
        });
    }

    [Fact]
    public void ApplyingAnAdjustment_ShowsItWithoutOpeningTheFileAgain()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var path = Path.Combine(temp.Path, "photo.png");
            using (var image = new MagickImage(MagickColors.SlateGray, 64, 48))
                image.Write(path, MagickFormat.Png);
            using var viewModel = new MainViewModel(new SettingsService(Path.Combine(temp.Path, "settings.db")));
            viewModel.OpenFile(path);
            Assert.DoesNotContain("edit preview", viewModel.DecoderUsed, StringComparison.Ordinal);
            var before = Bgra(viewModel.CurrentImage!);

            viewModel.ApplyAdjustment(path, ImageAdjustmentPlan.Default with { Lightness = 140 });

            PumpUntil(() => viewModel.DecoderUsed?.Contains("1 edit preview", StringComparison.Ordinal) == true, timeoutSeconds: 30);
            Assert.NotEqual(before, Bgra(viewModel.CurrentImage!));
        });
    }

    [Fact]
    public void CompareView_ShowsARawDevelopedByItsStep()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var raw = Path.Combine(temp.Path, "shot.dng");
            File.WriteAllBytes(raw, MagickSafeReaderTests.BuildDngWithPreview(previewSize: 16, rawWidth: 160, rawHeight: 120));
            var other = Path.Combine(temp.Path, "other.png");
            using (var image = new MagickImage(MagickColors.SlateGray, 160, 120))
                image.Write(other, MagickFormat.Png);
            var plan = RawDevelopPlan.Default with { Exposure = -1 };
            var stored = new NonDestructiveEditService().SetDevelopStep(raw, plan);
            Assert.True(stored.Success, stored.Message);
            using var viewModel = new MainViewModel(new SettingsService(Path.Combine(temp.Path, "settings.db")));
            viewModel.OpenFile(other);

            viewModel.StartCompareWithPath(raw);

            Assert.True(viewModel.IsCompareMode);
            var developed = RawDevelopService.TryLoad(raw, plan)!;
            Assert.Equal(Bgra(developed.Image), Bgra(viewModel.CompareImage!));
            Assert.NotEqual(Bgra(ImageLoader.Load(raw).Image), Bgra(viewModel.CompareImage!));
        });
    }

    private static byte[] Bgra(ImageSource source)
    {
        var bitmap = new FormatConvertedBitmap((BitmapSource)source, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return pixels;
    }

    private static void PumpUntil(Func<bool> condition, double timeoutSeconds)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(timeoutSeconds);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Timed out while waiting for dispatcher work.");

            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
    }

    private static void RunOnSta(Action action)
    {
        Exception? exception = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try
            {
                action();
            }
            catch (Exception ex)
            {
                exception = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (exception is not null)
            ExceptionDispatchInfo.Capture(exception).Throw();
    }
}

/// <summary>
/// CC0 camera RAW samples from raw.pixls.us. They are not committed; tests that need one skip
/// when it is absent. Put them under tests\Images.Tests\Fixtures\raw-samples (any subfolder), or
/// set IMAGES_RAW_SAMPLES to a folder that holds them.
/// </summary>
internal static class RawSamples
{
    private static readonly Dictionary<string, (string File, string Sha256, string Source)> Samples = new(StringComparer.OrdinalIgnoreCase)
    {
        ["canon"] = ("canon-eos-rebel-xt.cr2", "4B47BA27C0090EFA091AAF99BABC76D9A3E6F6F121B443D6C58C3CE7275CD770",
            "https://raw.pixls.us/getfile.php/1230/nice/Canon - EOS Digital Rebel XT - RAW (3:2).CR2"),
        ["nikon"] = ("nikon-d2h.nef", "155EDB938F884EA7372CE98D4FF5F965C3E413B43B95BC9923DA6E92082CF914",
            "https://raw.pixls.us/getfile.php/5227/nice/Nikon - D2H - 12bit 12bit compressed (Lossy (type 1)) (3:2).NEF"),
        ["sony"] = ("sony-ilce-7s.arw", "A35EBB2FBEC929DAA5BEB20D1CE5C15A8AAC7B1A7A231455387F3DF8A7442E07",
            "https://raw.pixls.us/getfile.php/1582/nice/Sony - ILCE-7S - 14bit 14bit compressed (3:2).ARW"),
        // 24 MP in 14 MB, for the timing test.
        ["canon24"] = ("canon-eos-m50-craw.cr3", "27A88FDAE82516BA136E12C2CC9B934F25DBAAAC24D64AB4E5517F8524463594",
            "https://raw.pixls.us/getfile.php/4656/nice/Canon - EOS M50 - 3:2.CR3")
    };

    public static string Sha256(string maker) => Samples[maker].Sha256;

    public static string PathOrSkip(string maker)
    {
        var (file, sha256, source) = Samples[maker];
        var path = Folders()
            .Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, file, SearchOption.AllDirectories))
            .FirstOrDefault();
        Assert.SkipWhen(
            path is null,
            $"The {maker} RAW sample isn't in this checkout. Download {source} (CC0) as tests\\Images.Tests\\Fixtures\\raw-samples\\{file}, or set IMAGES_RAW_SAMPLES to the folder that holds it.");
        Assert.Equal(sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path!))));
        return path!;
    }

    private static IEnumerable<string> Folders()
    {
        if (Environment.GetEnvironmentVariable("IMAGES_RAW_SAMPLES") is { Length: > 0 } configured)
            yield return configured;

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Images.sln")))
            directory = directory.Parent;
        if (directory is not null)
            yield return Path.Combine(directory.FullName, "tests", "Images.Tests", "Fixtures", "raw-samples");
    }
}
