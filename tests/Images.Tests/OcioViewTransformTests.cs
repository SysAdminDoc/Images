using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

// The view setting and the staged view are process-wide, so these run apart from every other test.
[Collection("TimingSensitive")]
public sealed class OcioViewTransformTests : IDisposable
{
    private const string SceneSpace = "Linear Rec.709 (sRGB)";
    private static readonly float[] Identity = [1, 0, 0, 0, 1, 0, 0, 0, 1];
    private readonly ToneMapOperator _operator = ImageLoader.HdrToneMapOperator;
    private readonly bool _colorManaged = ImageLoader.ColorManagedDisplay;

    public OcioViewTransformTests()
    {
        CodecRuntime.Configure();
        ImageLoader.HdrToneMapOperator = ToneMapOperator.Reinhard;
        ImageLoader.ColorManagedDisplay = false;
        ToneMapService.ViewTransformEnabled = false;
    }

    public void Dispose()
    {
        ToneMapService.ViewTransformEnabled = false;
        ToneMapService.ResetViewTransformForTests();
        ImageLoader.HdrToneMapOperator = _operator;
        ImageLoader.ColorManagedDisplay = _colorManaged;
    }

    [Fact]
    public void Cube_IdentityLookup_ReturnsItsInput()
    {
        var view = OcioViewTransform.FromCube(new StringReader(Cube(5, (r, g, b) => (r, g, b))), Identity, "Identity");
        var random = new Random(7);
        for (var i = 0; i < 1000; i++)
        {
            float r = random.NextSingle(), g = random.NextSingle(), b = random.NextSingle();
            view.Lookup(r, g, b, out var outR, out var outG, out var outB);
            Assert.Equal(r, outR, 1e-5);
            Assert.Equal(g, outG, 1e-5);
            Assert.Equal(b, outB, 1e-5);
        }
    }

    [Fact]
    public void Cube_LookupOfALinearFunction_IsExactBetweenGridPoints()
    {
        // Tetrahedral interpolation reproduces any affine map, whichever tetrahedron a point is in.
        static (float, float, float) Mix(float r, float g, float b) => (0.2f + 0.5f * g, 0.7f * b + 0.1f * r, 0.3f * r + 0.3f * g + 0.3f * b);
        var view = OcioViewTransform.FromCube(new StringReader(Cube(3, Mix)), Identity, "Mix");
        var random = new Random(11);
        for (var i = 0; i < 1000; i++)
        {
            float r = random.NextSingle(), g = random.NextSingle(), b = random.NextSingle();
            view.Lookup(r, g, b, out var outR, out var outG, out var outB);
            var (expectedR, expectedG, expectedB) = Mix(r, g, b);
            Assert.Equal(expectedR, outR, 1e-5);
            Assert.Equal(expectedG, outG, 1e-5);
            Assert.Equal(expectedB, outB, 1e-5);
        }
    }

    [Theory]
    [InlineData("LUT_1D_SIZE 4\n", "1D shaper")]
    [InlineData("DOMAIN_MAX 2 2 2\n", "0-1 range")]
    [InlineData("LUT_3D_SIZE 2\n", "LUT_3D_SIZE is missing or out of range")]
    public void Cube_RefusesWhatTheViewCannotApply(string firstLine, string reason)
    {
        // The last case repeats LUT_3D_SIZE, which a cube may only give once.
        var text = firstLine + Cube(2, (r, g, b) => (r, g, b));
        var error = Assert.Throws<InvalidDataException>(() => OcioViewTransform.FromCube(new StringReader(text), Identity, "Bad"));
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Cube_WithAnEntryMissing_IsRefused()
    {
        var text = Cube(3, (r, g, b) => (r, g, b));
        text = text[..text.TrimEnd('\n').LastIndexOf('\n')] + "\n";

        var error = Assert.Throws<InvalidDataException>(() => OcioViewTransform.FromCube(new StringReader(text), Identity, "Short"));
        Assert.Contains("26 entries", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AcesCct_MatchesTheAcesSpecification()
    {
        Assert.Equal(0.0729055341958355, OcioViewTransform.ToAcesCct(0f), 1e-6);
        // The linear toe and the log curve meet at 2^-7.
        Assert.Equal(0.1552511415525114, OcioViewTransform.ToAcesCct(0.0078125f), 1e-6);
        Assert.Equal(0.1552511415525114, OcioViewTransform.ToAcesCct(0.00781251f), 1e-6);
        Assert.Equal(0.4135884, OcioViewTransform.ToAcesCct(0.18f), 1e-6);
        Assert.Equal(0.5547945, OcioViewTransform.ToAcesCct(1f), 1e-6);
    }

    [Fact]
    public void SettingOff_LeavesTheToneMapPathAndItsStatusUnchanged()
    {
        using var temp = TestDirectory.Create();
        var path = WriteSceneLinearExr(Path.Combine(temp.Path, "scene.exr"), Ramp(64, 4));

        ToneMapService.OverrideViewTransformForTests(null);
        var unstaged = ImageLoader.Load(path);
        // A staged view that would paint everything one colour changes nothing while the setting is off.
        ToneMapService.OverrideViewTransformForTests(FlatView());
        var staged = ImageLoader.Load(path);

        Assert.Equal("Magick.NET · Reinhard tonemapped to SDR", staged.DecoderUsed);
        Assert.Equal(unstaged.DecoderUsed, staged.DecoderUsed);
        Assert.Equal(Bgra(unstaged), Bgra(staged));
        Assert.False(ToneMapService.UsesViewTransform(".exr"));
    }

    [Fact]
    public void SettingOn_DrawsThroughTheView_AndTheStatusBarSaysWhichTransformRan()
    {
        using var temp = TestDirectory.Create();
        var exr = WriteSceneLinearExr(Path.Combine(temp.Path, "scene.exr"), Ramp(64, 4));
        var tiff = Path.Combine(temp.Path, "deep.tif");
        using (var deep = new MagickImage(new MagickColor(40000, 20000, 10000), 16, 16) { Depth = 16 })
            deep.Write(tiff, MagickFormat.Tiff);
        ToneMapService.ViewTransformEnabled = true;

        ToneMapService.OverrideViewTransformForTests(FlatView());
        var viewed = ImageLoader.Load(exr);
        Assert.Equal("Magick.NET · Flat view (OpenColorIO) tonemapped to SDR · color managed", viewed.DecoderUsed);
        var pixels = Bgra(viewed);
        for (var i = 0; i < pixels.Length; i += 4)
        {
            Assert.InRange(pixels[i], 254, 255);     // blue 1.0
            Assert.InRange(pixels[i + 1], 152, 154); // green 0.6
            Assert.InRange(pixels[i + 2], 50, 52);   // red 0.2
        }

        // A 16-bit TIFF is deep but not scene-linear, so it keeps the curve and says so.
        var curve = ImageLoader.Load(tiff);
        Assert.EndsWith("Reinhard tonemapped to SDR · not color managed", curve.DecoderUsed, StringComparison.Ordinal);

        // Without a staged view the EXR keeps the curve too.
        ToneMapService.OverrideViewTransformForTests(null);
        var unstaged = ImageLoader.Load(exr);
        Assert.Equal("Magick.NET · Reinhard tonemapped to SDR · not color managed", unstaged.DecoderUsed);
    }

    [Fact]
    public void AcesView_MatchesOcioconvertFromTheSameConfig_WithinOneLevelPerChannel()
    {
        var bundle = Path.Combine(AppContext.BaseDirectory, OcioViewTransform.BundleFolder);
        var manifestPath = Path.Combine(bundle, OcioViewTransform.ManifestFileName);
        Assert.SkipUnless(File.Exists(manifestPath), $"No OpenColorIO view is staged in {bundle}; run scripts/Prepare-OcioLuts.ps1.");
        var tools = Environment.GetEnvironmentVariable("IMAGES_OCIO_TOOLS");
        var ocioconvert = string.IsNullOrWhiteSpace(tools) ? "" : Path.Combine(tools, "ocioconvert.exe");
        Assert.SkipUnless(File.Exists(ocioconvert), "Set IMAGES_OCIO_TOOLS to a folder holding ocioconvert.exe and OpenColorIO_2_6.dll from the opencolorio 2.6.0 wheel.");

        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var config = manifest.RootElement.GetProperty("config").GetString()!;
        var display = manifest.RootElement.GetProperty("display").GetString()!;
        var view = manifest.RootElement.GetProperty("view").GetString()!;
        Assert.Equal(SceneSpace, manifest.RootElement.GetProperty("sceneSpace").GetString());
        Assert.NotNull(ToneMapService.ViewTransform);
        ToneMapService.ViewTransformEnabled = true;

        using var temp = TestDirectory.Create();
        var report = new StringBuilder();
        var worst = 0;
        foreach (var (name, picture) in new[] { ("ramp", Ramp(256, 8)), ("colours", Colours()) })
        {
            var input = WriteSceneLinearExr(Path.Combine(temp.Path, name + ".exr"), picture);
            var reference = Path.Combine(temp.Path, name + "-ocioconvert.exr");
            RunOcioconvert(ocioconvert, temp.Path, config, input, reference, display, view);

            var shown = ImageLoader.Load(input);
            Assert.Contains("color managed", shown.DecoderUsed, StringComparison.Ordinal);
            var actual = Bgra(shown);
            using var expected = new MagickImage(reference);
            var expectedValues = expected.GetPixelsUnsafe().ToArray()!;
            var channels = (int)expected.ChannelCount;
            var largest = 0;
            var where = "";
            for (var pixel = 0; pixel < picture.Width * picture.Height; pixel++)
            {
                for (var channel = 0; channel < 3; channel++)
                {
                    var want = (int)Math.Round(Math.Clamp(expectedValues[pixel * channels + channel] / Quantum.Max, 0f, 1f) * 255f);
                    var got = actual[pixel * 4 + (2 - channel)];
                    if (Math.Abs(want - got) <= largest)
                        continue;
                    largest = Math.Abs(want - got);
                    where = $"pixel {pixel % picture.Width},{pixel / picture.Width} channel {channel}: {got} shown, {want} from ocioconvert";
                }
            }

            report.Append(CultureInfo.InvariantCulture, $"{name}: largest difference {largest}/255 ({where}); ");
            worst = Math.Max(worst, largest);
        }

        Assert.True(worst <= 1, report.ToString());
    }

    private static void RunOcioconvert(string tool, string workingDirectory, string config, string input, string output, string display, string view)
    {
        var start = new ProcessStartInfo(tool)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "--iconfig", config, "--view", input, SceneSpace, output, display, view })
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var lines = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(60_000), "ocioconvert did not finish in 60 s.");
        Assert.True(process.ExitCode == 0 && File.Exists(output), $"ocioconvert failed ({process.ExitCode}): {lines} {errors.Result}");
    }

    private sealed record Picture(int Width, int Height, float[] Rgb);

    // Exposures from 2^-12 to 2^8 of diffuse white across, in neutral and three tinted rows.
    private static Picture Ramp(int width, int rows)
    {
        (float R, float G, float B)[] tints = [(1, 1, 1), (1, 0.6f, 0.3f), (0.3f, 0.5f, 1), (0.4f, 1, 0.3f)];
        var rgb = new float[width * rows * 3];
        for (var y = 0; y < rows; y++)
        {
            var tint = tints[y % tints.Length];
            for (var x = 0; x < width; x++)
            {
                var exposure = MathF.Pow(2f, -12f + 20f * x / (width - 1));
                var i = (y * width + x) * 3;
                rgb[i] = tint.R * exposure;
                rgb[i + 1] = tint.G * exposure;
                rgb[i + 2] = tint.B * exposure;
            }
        }
        return new Picture(width, rows, rgb);
    }

    // 36 hues by 8 saturations by 4 exposures: the colours a photograph or a render holds.
    private static Picture Colours()
    {
        const int hues = 36, saturations = 8;
        float[] exposures = [0.05f, 0.18f, 0.7f, 2.5f];
        var width = hues;
        var height = saturations * exposures.Length;
        var rgb = new float[width * height * 3];
        for (var e = 0; e < exposures.Length; e++)
        {
            for (var s = 0; s < saturations; s++)
            {
                var saturation = 0.1f * (s + 1);
                for (var h = 0; h < hues; h++)
                {
                    var (r, g, b) = HueToRgb(h / (float)hues);
                    var i = (((e * saturations) + s) * width + h) * 3;
                    rgb[i] = exposures[e] * (1 - saturation + saturation * r);
                    rgb[i + 1] = exposures[e] * (1 - saturation + saturation * g);
                    rgb[i + 2] = exposures[e] * (1 - saturation + saturation * b);
                }
            }
        }
        return new Picture(width, height, rgb);
    }

    private static (float R, float G, float B) HueToRgb(float hue)
    {
        static float Channel(float n, float hue)
        {
            var k = (n + hue * 6) % 6;
            return 1 - Math.Clamp(Math.Min(k, 4 - k), 0, 1);
        }
        return (Channel(5, hue), Channel(3, hue), Channel(1, hue));
    }

    private static string WriteSceneLinearExr(string path, Picture picture)
    {
        using var image = new MagickImage();
        var quantum = picture.Rgb.Select(value => value * Quantum.Max).ToArray();
        image.ReadPixels(quantum, new PixelReadSettings((uint)picture.Width, (uint)picture.Height, StorageType.Quantum, PixelMapping.RGB));
        image.Write(path, MagickFormat.Exr);

        // The file must hold the scene values, highlights above 1 included, or the comparison means nothing.
        using var back = new MagickImage(path);
        var values = back.GetPixelsUnsafe().ToArray()!;
        Assert.Equal(picture.Rgb.Max(), values.Max() / Quantum.Max, 0.01 * picture.Rgb.Max());
        return path;
    }

    private static OcioViewTransform FlatView()
        => OcioViewTransform.FromCube(new StringReader(Cube(2, (_, _, _) => (0.2f, 0.6f, 1f))), Identity, "Flat");

    private static string Cube(int size, Func<float, float, float, (float R, float G, float B)> map)
    {
        var text = new StringBuilder();
        text.Append("TITLE \"test\"\n# generated\nLUT_3D_SIZE ").Append(size).Append('\n');
        for (var b = 0; b < size; b++)
        {
            for (var g = 0; g < size; g++)
            {
                for (var r = 0; r < size; r++)
                {
                    var (outR, outG, outB) = map(r / (size - 1f), g / (size - 1f), b / (size - 1f));
                    text.Append(CultureInfo.InvariantCulture, $"{outR:R} {outG:R} {outB:R}\n");
                }
            }
        }
        return text.ToString();
    }

    private static byte[] Bgra(ImageLoader.LoadResult result)
    {
        var bitmap = (BitmapSource)result.Image;
        Assert.Equal(32, bitmap.Format.BitsPerPixel);
        var bytes = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(bytes, bitmap.PixelWidth * 4, 0);
        return bytes;
    }
}
