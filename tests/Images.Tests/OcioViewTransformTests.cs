using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Localization;
using Images.Services;
using Images.ViewModels;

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
        ToneMapService.ViewDisplay = OcioDisplay.Automatic;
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
        Assert.Equal(ToneMapping.Curve, staged.ToneMapping);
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
        Assert.Equal("Magick.NET · Flat view (OpenColorIO) tonemapped to SDR", viewed.DecoderUsed);
        Assert.Equal(ToneMapping.View, viewed.ToneMapping);
        var pixels = Bgra(viewed);
        for (var i = 0; i < pixels.Length; i += 4)
        {
            Assert.InRange(pixels[i], 254, 255);     // blue 1.0
            Assert.InRange(pixels[i + 1], 152, 154); // green 0.6
            Assert.InRange(pixels[i + 2], 50, 52);   // red 0.2
        }

        // A 16-bit TIFF is deep but not scene-linear, so it keeps the curve, which the chip says.
        var curve = ImageLoader.Load(tiff);
        Assert.EndsWith("Reinhard tonemapped to SDR", curve.DecoderUsed, StringComparison.Ordinal);
        Assert.Equal(ToneMapping.Curve, curve.ToneMapping);

        // Without a staged view the EXR keeps the curve too.
        ToneMapService.OverrideViewTransformForTests(null);
        var unstaged = ImageLoader.Load(exr);
        Assert.Equal("Magick.NET · Reinhard tonemapped to SDR", unstaged.DecoderUsed);
        Assert.Equal(ToneMapping.Curve, unstaged.ToneMapping);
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
            Assert.Equal(ToneMapping.View, shown.ToneMapping);
            worst = Math.Max(worst, Compare(name, picture, shown, reference, report));
        }

        Assert.True(worst <= 1, report.ToString());
    }

    [Theory]
    [InlineData("ACES2065-1")]
    [InlineData("ACEScg")]
    public void AcesView_OfAnExrInAcesPrimaries_MatchesOcioconvertFromThatSpace_WithinOneLevelPerChannel(string space)
    {
        var bundle = Path.Combine(AppContext.BaseDirectory, OcioViewTransform.BundleFolder);
        var manifestPath = Path.Combine(bundle, OcioViewTransform.ManifestFileName);
        Assert.SkipUnless(File.Exists(manifestPath), $"No OpenColorIO view is staged in {bundle}; run scripts/Prepare-OcioLuts.ps1.");
        var tools = Environment.GetEnvironmentVariable("IMAGES_OCIO_TOOLS");
        var ocioconvert = string.IsNullOrWhiteSpace(tools) ? "" : Path.Combine(tools, "ocioconvert.exe");
        Assert.SkipUnless(File.Exists(ocioconvert), "Set IMAGES_OCIO_TOOLS to a folder holding ocioconvert.exe and OpenColorIO_2_6.dll from the opencolorio 2.6.0 wheel.");

        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var root = manifest.RootElement;
        Assert.SkipUnless(root.TryGetProperty("sceneSpaces", out var spaces), "The staged view predates per-space matrices; rerun scripts/Prepare-OcioLuts.ps1.");
        // The file names its space only by its primaries, as an EXR from a renderer or a camera does.
        var chromaticities = spaces.EnumerateArray()
            .Single(entry => entry.GetProperty("space").GetString() == space)
            .GetProperty("chromaticities").EnumerateArray().Select(value => value.GetSingle()).ToArray();
        ToneMapService.ViewTransformEnabled = true;

        using var temp = TestDirectory.Create();
        var report = new StringBuilder();
        var worst = 0;
        foreach (var (name, picture) in new[] { ("ramp", Ramp(256, 8)), ("colours", Colours()) })
        {
            var input = Path.Combine(temp.Path, name + ".exr");
            ExrFile.Write(input, picture.Width, picture.Height, picture.Rgb, chromaticities);
            var reference = Path.Combine(temp.Path, name + "-ocioconvert.exr");
            RunOcioconvert(ocioconvert, temp.Path, root.GetProperty("config").GetString()!, input, reference,
                root.GetProperty("display").GetString()!, root.GetProperty("view").GetString()!, space);

            worst = Math.Max(worst, Compare(name, picture, ImageLoader.Load(input), reference, report));
        }

        Assert.True(worst <= 1, report.ToString());
    }

    [Fact]
    public void ACachedPyramid_IsRebuiltWhenTheMappingChanges_AndReusedWhileItDoesNot()
    {
        using var temp = TestDirectory.Create();
        var cache = Path.Combine(temp.Path, "cache");
        var exr = WriteSceneLinearExr(Path.Combine(temp.Path, "scene.exr"), Ramp(300, 40));
        var tiff = Path.Combine(temp.Path, "plain.tif");
        using (var plain = new MagickImage(new MagickColor(40000, 20000, 10000), 300, 40) { Depth = 8 })
            plain.Write(tiff, MagickFormat.Tiff);

        string Build(string path, out DateTime written)
        {
            var info = TileService.BuildPyramid(path, cache);
            written = File.GetLastWriteTimeUtc(Path.Combine(info.CacheDirectory, "pyramid.json"));
            return info.ToneMapKey!;
        }

        Assert.Equal("curve:Reinhard", Build(exr, out var first));
        Assert.Equal("curve:Reinhard", Build(exr, out var again));
        Assert.Equal(first, again);

        ImageLoader.HdrToneMapOperator = ToneMapOperator.Hable;
        Assert.Equal("curve:Hable", Build(exr, out _));

        ToneMapService.ViewTransformEnabled = true;
        ToneMapService.OverrideViewTransformForTests(FlatView());
        Assert.Equal("view:sRGB - Display|Flat|2", Build(exr, out var viewed));
        // The view ignores the operator, so changing it keeps the view's pyramid.
        ImageLoader.HdrToneMapOperator = ToneMapOperator.Aces;
        Build(exr, out var stillViewed);
        Assert.Equal(viewed, stillViewed);

        ToneMapService.OverrideViewTransformForTests(OcioViewTransform.FromCube(
            new StringReader(Cube(2, (r, g, b) => (r, g, b))), Identity, "P3", display: OcioViewTransform.DisplayP3Display));
        Assert.Equal("view:Display P3 - Display|P3|2", Build(exr, out _));

        // An 8-bit TIFF needs no mapping, so its pyramid serves under any setting.
        Assert.Equal(TileService.NotToneMapped, Build(tiff, out var plainFirst));
        ToneMapService.ViewTransformEnabled = false;
        Build(tiff, out var plainAgain);
        Assert.Equal(plainFirst, plainAgain);
    }

    // The view setting used to stay behind in the viewer, so the decode host drew the curve while
    // the viewer said "view", and a gallery tile of an EXR wasn't tone mapped at all.
    [Fact]
    public void TheDecodeHost_MapsAnExrAndItsThumbnailTheWayTheViewerAsks()
    {
        using var temp = TestDirectory.Create();
        var path = WriteSceneLinearExr(Path.Combine(temp.Path, "blocks.exr"), Blocks());
        using var pool = new DecodeHostPool(DecodeHostTests.HostPath(), deadline: DecodeHostPool.ViewDeadline);
        var choices = new List<ToneMapChoice>
        {
            new(ToneMapOperator.Reinhard, ToneMapView.Curve),
            new(ToneMapOperator.Hable, ToneMapView.Curve),
        };
        // The child reads the view staged beside it, so that part needs scripts\Prepare-OcioLuts.ps1 to have run.
        if (ViewIsStagedIn(AppContext.BaseDirectory) && ViewIsStagedIn(pool.HostDirectory))
            choices.Add(new ToneMapChoice(ToneMapOperator.Reinhard, ToneMapView.Srgb));

        var tiles = new List<string>();
        foreach (var choice in choices)
        {
            var request = new ViewDecodeRequest(ViewDecodeMode.Still, ".exr")
            {
                Path = path,
                ToneMapOperator = choice.Operator,
                ToneMapView = choice.View,
            };
            var viewer = ViewDecoder.Decode(request).Frames[0];
            Assert.Equal(viewer.Bgra, pool.DecodeView(request).Frames[0].Bgra);

            var tile = pool.Decode(path, BlockEdge, toneMap: choice);
            Assert.Equal((BlockEdge, BlockEdge), (tile.Width, tile.Height));
            foreach (var (x, y) in BlockCentres)
            {
                for (var channel = 0; channel < 3; channel++)
                {
                    var full = viewer.Bgra[(y * viewer.Width + x) * 4 + channel];
                    var small = tile.Bgra[(y / 2 * tile.Width + x / 2) * 4 + channel];
                    Assert.InRange(small - full, -2, 2);
                }
            }
            tiles.Add(Convert.ToHexString(tile.Bgra));
        }

        Assert.Equal(choices.Count, tiles.Distinct().Count());
    }

    [Fact]
    public void ABatchCopyOfAnExr_IsMappedLikeTheViewer_ByTheCurveOrTheView()
    {
        using var temp = TestDirectory.Create();
        var path = WriteSceneLinearExr(Path.Combine(temp.Path, "blocks.exr"), Blocks());
        var preset = new BatchProcessorPreset("To JPEG", ".jpg", 95, 0, 0);

        byte[] Copy(string folder)
        {
            var output = Directory.CreateDirectory(Path.Combine(temp.Path, folder)).FullName;
            var item = Assert.Single(new BatchProcessorService().Run([path], preset, output, dryRun: false).Items);
            Assert.True(item.Success, item.Error);
            using var written = new MagickImage(item.FinalPath);
            Assert.Equal((uint)(BlockEdge * 2), written.Width);
            return written.GetPixels().ToByteArray(PixelMapping.RGB)!;
        }

        ImageLoader.HdrToneMapOperator = ToneMapOperator.Hable;
        var viewer = ViewDecoder.Decode(new ViewDecodeRequest(ViewDecodeMode.Still, ".exr")
        {
            Path = path,
            ToneMapOperator = ToneMapOperator.Hable,
        }).Frames[0];
        var curved = Copy("curve");
        foreach (var (x, y) in BlockCentres)
        {
            var at = y * viewer.Width + x;
            Assert.InRange(curved[at * 3] - viewer.Bgra[at * 4 + 2], -3, 3);
            Assert.InRange(curved[at * 3 + 1] - viewer.Bgra[at * 4 + 1], -3, 3);
            Assert.InRange(curved[at * 3 + 2] - viewer.Bgra[at * 4], -3, 3);
        }

        // The view in these tests paints every pixel (0.2, 0.6, 1).
        ToneMapService.ViewTransformEnabled = true;
        ToneMapService.OverrideViewTransformForTests(FlatView());
        var viewed = Copy("view");
        foreach (var (x, y) in BlockCentres)
        {
            var at = (y * viewer.Width + x) * 3;
            Assert.InRange(viewed[at] - 51, -3, 3);
            Assert.InRange(viewed[at + 1] - 153, -3, 3);
            Assert.InRange(viewed[at + 2] - 255, -3, 3);
        }
    }

    [Fact]
    public void TheHdrNote_FollowsTheDecodersFlag_NotItsWords_UnderThePseudoLocale()
    {
        var previous = Strings.Culture;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("qps-ploc");
            using var temp = TestDirectory.Create();
            var exr = WriteSceneLinearExr(Path.Combine(temp.Path, "scene.exr"), Ramp(16, 4));
            var hdr = DisplayColorService.CreateStateForTest(
                @"\\.\DISPLAY1", true, true, null, null,
                hdrCapabilitiesKnown: true, hdrActive: true, hdrColorSpace: "RGB PQ (BT.2020)");
            ToneMapService.ViewTransformEnabled = true;

            ToneMapService.OverrideViewTransformForTests(FlatView());
            var viewed = ImageLoader.Load(exr);
            Assert.StartsWith("[!", viewed.DecoderUsed, StringComparison.Ordinal);
            Assert.Equal(ToneMapping.View, viewed.ToneMapping);
            Assert.StartsWith("[!", MainViewModel.BuildHdrDisplayStatus(viewed.ToneMapping, hdr), StringComparison.Ordinal);

            ToneMapService.OverrideViewTransformForTests(null);
            var curve = ImageLoader.Load(exr);
            Assert.StartsWith("[!", curve.DecoderUsed, StringComparison.Ordinal);
            Assert.Equal(ToneMapping.Curve, curve.ToneMapping);
            Assert.Equal(Strings.MainHdrDisplayTonemappedStatus, MainViewModel.BuildHdrDisplayStatus(curve.ToneMapping, hdr));
        }
        finally
        {
            Strings.Culture = previous;
        }
    }

    [Fact]
    public void DisplayP3View_MatchesOcioconvertsP3View_WithinOneLevelPerChannel()
    {
        var bundle = Path.Combine(AppContext.BaseDirectory, OcioViewTransform.BundleFolder);
        var manifestPath = Path.Combine(bundle, OcioViewTransform.ManifestFileName);
        Assert.SkipUnless(File.Exists(manifestPath), $"No OpenColorIO view is staged in {bundle}; run scripts/Prepare-OcioLuts.ps1.");
        var tools = Environment.GetEnvironmentVariable("IMAGES_OCIO_TOOLS");
        var ocioconvert = string.IsNullOrWhiteSpace(tools) ? "" : Path.Combine(tools, "ocioconvert.exe");
        Assert.SkipUnless(File.Exists(ocioconvert), "Set IMAGES_OCIO_TOOLS to a folder holding ocioconvert.exe and OpenColorIO_2_6.dll from the opencolorio 2.6.0 wheel.");

        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var root = manifest.RootElement;
        Assert.SkipUnless(root.TryGetProperty("views", out var views), "The staged view predates the Display P3 view; rerun scripts/Prepare-OcioLuts.ps1.");
        var p3 = views.EnumerateArray().Single(entry => entry.GetProperty("display").GetString() == OcioViewTransform.DisplayP3Display);
        ToneMapService.ViewDisplay = OcioDisplay.DisplayP3;
        ToneMapService.ViewTransformEnabled = true;
        Assert.True(ToneMapService.ViewTransform?.OutputIsDisplayP3);

        using var temp = TestDirectory.Create();
        var report = new StringBuilder();
        var worst = 0;
        foreach (var (name, picture) in new[] { ("ramp", Ramp(256, 8)), ("colours", Colours()) })
        {
            var input = WriteSceneLinearExr(Path.Combine(temp.Path, name + ".exr"), picture);
            var reference = Path.Combine(temp.Path, name + "-ocioconvert.exr");
            RunOcioconvert(ocioconvert, temp.Path, root.GetProperty("config").GetString()!, input, reference,
                OcioViewTransform.DisplayP3Display, p3.GetProperty("view").GetString()!);

            // Color management is off here, so the P3-encoded values reach the bitmap as they are.
            var shown = ImageLoader.Load(input);
            Assert.Contains("(P3 D65) view (OpenColorIO)", shown.DecoderUsed, StringComparison.Ordinal);
            worst = Math.Max(worst, Compare(name, picture, shown, reference, report));
        }

        Assert.True(worst <= 1, report.ToString());
    }

    [Fact]
    public void DisplayP3_IsPickedForAP3Monitor_AndItsOutputIsTaggedWithARealDisplayP3Profile()
    {
        // CSS Color 4 gives sRGB red as color(display-p3 0.9175 0.2003 0.1386): 234, 51, 35 in 8 bits.
        var displayP3 = new ColorProfile(IccMatrixProfile.DisplayP3);
        Assert.Equal("Display P3", displayP3.Description);
        using (var red = new MagickImage(new MagickColor(Quantum.Max, 0, 0), 1, 1))
        {
            red.TransformColorSpace(ColorProfiles.SRGB, displayP3);
            var pixel = red.GetPixels().GetPixel(0, 0).ToColor()!;
            Assert.InRange(pixel.R / 257.0, 233, 235);
            Assert.InRange(pixel.G / 257.0, 50, 52);
            Assert.InRange(pixel.B / 257.0, 34, 36);
        }

        var p3Monitor = DisplayColorService.CreateStateForTest("P3", true, false, "p3.icc", IccMatrixProfile.DisplayP3);
        var srgbMonitor = DisplayColorService.CreateStateForTest("sRGB", true, false, "srgb.icc", ColorProfiles.SRGB.ToByteArray());
        var adobeMonitor = DisplayColorService.CreateStateForTest("Adobe", true, false, "adobe.icc", ColorProfiles.AdobeRGB1998.ToByteArray());
        var advancedColor = DisplayColorService.CreateStateForTest("P3 ACM", true, true, "p3.icc", IccMatrixProfile.DisplayP3);
        Assert.True(ToneMapService.UsesDisplayP3(p3Monitor));
        Assert.False(ToneMapService.UsesDisplayP3(srgbMonitor));
        Assert.False(ToneMapService.UsesDisplayP3(adobeMonitor));
        // With Advanced Color on, Windows takes the app's sRGB to the screen itself.
        Assert.False(ToneMapService.UsesDisplayP3(advancedColor));
        ToneMapService.ViewDisplay = OcioDisplay.Srgb;
        Assert.False(ToneMapService.UsesDisplayP3(p3Monitor));
        ToneMapService.ViewDisplay = OcioDisplay.DisplayP3;
        Assert.True(ToneMapService.UsesDisplayP3(srgbMonitor));

        // The P3 view's result carries the profile, so color management takes it on to the screen.
        using var temp = TestDirectory.Create();
        var exr = WriteSceneLinearExr(Path.Combine(temp.Path, "scene.exr"), Ramp(16, 4));
        ToneMapService.OverrideViewTransformForTests(OcioViewTransform.FromCube(
            new StringReader(Cube(2, (_, _, _) => (1f, 0f, 0f))), Identity, "P3 red", display: OcioViewTransform.DisplayP3Display));
        ToneMapService.ViewTransformEnabled = true;
        ImageLoader.ColorManagedDisplay = true;
        var shown = ImageLoader.Load(exr);
        Assert.Contains("wider colors clipped", shown.DecoderUsed, StringComparison.Ordinal);
        var pixels = Bgra(shown);
        Assert.InRange(pixels[2], 254, 255); // P3 red, clipped to sRGB red
        Assert.InRange(pixels[1], 0, 1);
        Assert.InRange(pixels[0], 0, 1);
    }

    [Fact]
    public void ExrChromaticities_PickTheViewsMatrixForTheirSpace_AndMoveToRec709BeforeTheCurve()
    {
        // Matrices to ACEScg as ociobakelut 2.6.0 gives them from the studio config (2026-12-24):
        // unlisted primaries must get the same Bradford-adapted matrix the config holds.
        float[] p3 = [0.680f, 0.320f, 0.265f, 0.690f, 0.150f, 0.060f, 0.3127f, 0.3290f];
        float[] rec2020 = [0.708f, 0.292f, 0.170f, 0.797f, 0.131f, 0.046f, 0.3127f, 0.3290f];
        float[] ap0 = [0.7347f, 0.2653f, 0f, 1f, 0.0001f, -0.077f, 0.32168f, 0.33767f];
        AssertMatrix([0.613097f, 0.339523f, 0.047379f, 0.070194f, 0.916354f, 0.013452f, 0.020616f, 0.10957f, 0.869815f], SceneChromaticities.Conversion(SceneChromaticities.Rec709, SceneChromaticities.AcesCg));
        AssertMatrix([0.735798f, 0.212166f, 0.052036f, 0.04718f, 0.938046f, 0.014774f, 0.003564f, 0.041142f, 0.955294f], SceneChromaticities.Conversion(p3, SceneChromaticities.AcesCg));
        AssertMatrix([0.974895f, 0.019599f, 0.005506f, 0.00218f, 0.995535f, 0.002285f, 0.004797f, 0.024532f, 0.970671f], SceneChromaticities.Conversion(rec2020, SceneChromaticities.AcesCg));
        AssertMatrix([1.451439f, -0.236511f, -0.214929f, -0.076554f, 1.17623f, -0.099676f, 0.008316f, -0.006032f, 0.997716f], SceneChromaticities.Conversion(ap0, SceneChromaticities.AcesCg));

        using var temp = TestDirectory.Create();
        // ImageMagick refuses an EXR one pixel wide or one row tall, which the format allows, so 2 x 2.
        float[] pixel = [0.5f, 0.1f, 0.02f, 3f, 1.5f, 0.25f, 0.05f, 0.2f, 0.6f, 0.18f, 0.18f, 0.18f];
        var untagged = Path.Combine(temp.Path, "untagged.exr");
        var aces = Path.Combine(temp.Path, "ap0.exr");
        var wide = Path.Combine(temp.Path, "p3.exr");
        ExrFile.Write(untagged, 2, 2, pixel, null);
        ExrFile.Write(aces, 2, 2, pixel, ap0);
        ExrFile.Write(wide, 2, 2, pixel, p3);

        // An identity cube shows the ACEScct values themselves, so each file's matrix can be read back.
        // The listed AP0 space carries a channel swap, which no worked-out matrix would give.
        float[] swap = [0, 0, 1, 0, 1, 0, 1, 0, 0];
        var view = OcioViewTransform.FromCube(new StringReader(Cube(2, (r, g, b) => (r, g, b))), Identity, "Identity",
            [new OcioViewTransform.SceneSpace("ACES2065-1", ap0, swap)]);
        ToneMapService.OverrideViewTransformForTests(view);
        ToneMapService.ViewTransformEnabled = true;
        AssertShownThrough(Identity, ImageLoader.Load(untagged), pixel);
        AssertShownThrough(swap, ImageLoader.Load(aces), pixel);
        AssertShownThrough(SceneChromaticities.Conversion(p3, SceneChromaticities.AcesCg)!, ImageLoader.Load(wide), pixel);

        // With the view off, the AP0 file draws as the same scene stored in Rec.709 primaries does.
        ToneMapService.ViewTransformEnabled = false;
        var toRec709 = SceneChromaticities.Conversion(ap0, SceneChromaticities.Rec709)!;
        var converted = new float[pixel.Length];
        for (var i = 0; i < pixel.Length; i += 3)
        {
            for (var row = 0; row < 3; row++)
                converted[i + row] = toRec709[row * 3] * pixel[i] + toRec709[row * 3 + 1] * pixel[i + 1] + toRec709[row * 3 + 2] * pixel[i + 2];
        }
        var rec709 = Path.Combine(temp.Path, "rec709.exr");
        ExrFile.Write(rec709, 2, 2, converted, null);
        var expected = Bgra(ImageLoader.Load(rec709));
        var actual = Bgra(ImageLoader.Load(aces));
        Assert.NotEqual(Bgra(ImageLoader.Load(untagged)), actual);
        for (var i = 0; i < expected.Length; i++)
            Assert.InRange(actual[i] - expected[i], -1, 1);
    }

    private static void AssertMatrix(float[] expected, float[]? actual)
    {
        Assert.NotNull(actual);
        for (var i = 0; i < 9; i++)
            Assert.True(Math.Abs(expected[i] - actual[i]) < 1e-4, $"Entry {i}: {actual[i]} worked out, {expected[i]} from the config.");
    }

    private static void AssertShownThrough(float[] matrix, ImageLoader.LoadResult shown, float[] scene)
    {
        var bytes = Bgra(shown);
        for (var pixel = 0; pixel < scene.Length / 3; pixel++)
        {
            for (var row = 0; row < 3; row++)
            {
                var linear = matrix[row * 3] * scene[pixel * 3] + matrix[row * 3 + 1] * scene[pixel * 3 + 1] + matrix[row * 3 + 2] * scene[pixel * 3 + 2];
                var want = (int)Math.Round(Math.Clamp(OcioViewTransform.ToAcesCct(linear), 0f, 1f) * 255f);
                Assert.InRange(bytes[pixel * 4 + (2 - row)], want - 1, want + 1);
            }
        }
    }

    // The largest 8-bit difference between what the viewer shows and what ocioconvert wrote.
    private static int Compare(string name, Picture picture, ImageLoader.LoadResult shown, string reference, StringBuilder report)
    {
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
        return largest;
    }

    private static void RunOcioconvert(string tool, string workingDirectory, string config, string input, string output, string display, string view, string inputSpace = SceneSpace)
    {
        var start = new ProcessStartInfo(tool)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "--iconfig", config, "--view", input, inputSpace, output, display, view })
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

    private const int BlockEdge = 32;
    private static readonly (int X, int Y)[] BlockCentres = [(16, 16), (48, 16), (16, 48), (48, 48)];

    // Four flat squares, from deep shadow to a light forty times past white. A thumbnail at half
    // size averages each square into itself, so it compares with the full picture pixel for pixel.
    private static Picture Blocks()
    {
        const int size = BlockEdge * 2;
        (float R, float G, float B)[] squares = [(0.02f, 0.03f, 0.05f), (0.5f, 0.4f, 0.3f), (2f, 1.5f, 1f), (30f, 20f, 40f)];
        var rgb = new float[size * size * 3];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var (r, g, b) = squares[(y / BlockEdge * 2) + (x / BlockEdge)];
                var i = (y * size + x) * 3;
                rgb[i] = r;
                rgb[i + 1] = g;
                rgb[i + 2] = b;
            }
        }
        return new Picture(size, size, rgb);
    }

    private static bool ViewIsStagedIn(string folder)
        => File.Exists(Path.Combine(folder, OcioViewTransform.BundleFolder, OcioViewTransform.ManifestFileName));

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

    /// <summary>
    /// Writes an uncompressed 32-bit float OpenEXR file, with a chromaticities attribute when given:
    /// ImageMagick writes EXRs without one, and the attribute is what these tests are about.
    /// </summary>
    private static class ExrFile
    {
        public static void Write(string path, int width, int height, float[] rgb, IReadOnlyList<float>? chromaticities)
        {
            using var stream = File.Create(path);
            using var writer = new BinaryWriter(stream);
            writer.Write(20000630);
            writer.Write(2);
            Attribute(writer, "channels", "chlist", Bytes(channels =>
            {
                // Channels are listed by name, so blue, green, red; 2 is 32-bit float.
                foreach (var name in "BGR")
                {
                    channels.Write((byte)name);
                    channels.Write((byte)0);
                    channels.Write(2);
                    channels.Write(0);
                    channels.Write(1);
                    channels.Write(1);
                }
                channels.Write((byte)0);
            }));
            Attribute(writer, "compression", "compression", [0]);
            var window = Bytes(box =>
            {
                box.Write(0);
                box.Write(0);
                box.Write(width - 1);
                box.Write(height - 1);
            });
            Attribute(writer, "dataWindow", "box2i", window);
            Attribute(writer, "displayWindow", "box2i", window);
            Attribute(writer, "lineOrder", "lineOrder", [0]);
            Attribute(writer, "pixelAspectRatio", "float", BitConverter.GetBytes(1f));
            Attribute(writer, "screenWindowCenter", "v2f", new byte[8]);
            Attribute(writer, "screenWindowWidth", "float", BitConverter.GetBytes(1f));
            if (chromaticities is not null)
                Attribute(writer, "chromaticities", "chromaticities", Bytes(values => { foreach (var value in chromaticities) values.Write(value); }));
            writer.Write((byte)0);

            // Without compression every scan line is its own block: its y, its size, then each channel's row.
            var lineBytes = width * 3 * 4;
            var firstLine = stream.Position + 8L * height;
            for (var y = 0; y < height; y++)
                writer.Write((ulong)(firstLine + (long)y * (8 + lineBytes)));
            for (var y = 0; y < height; y++)
            {
                writer.Write(y);
                writer.Write(lineBytes);
                for (var channel = 2; channel >= 0; channel--)
                {
                    for (var x = 0; x < width; x++)
                        writer.Write(rgb[(y * width + x) * 3 + channel]);
                }
            }
        }

        private static void Attribute(BinaryWriter writer, string name, string type, byte[] value)
        {
            writer.Write(Encoding.ASCII.GetBytes(name));
            writer.Write((byte)0);
            writer.Write(Encoding.ASCII.GetBytes(type));
            writer.Write((byte)0);
            writer.Write(value.Length);
            writer.Write(value);
        }

        private static byte[] Bytes(Action<BinaryWriter> fill)
        {
            using var memory = new MemoryStream();
            using (var writer = new BinaryWriter(memory))
                fill(writer);
            return memory.ToArray();
        }
    }

    [Fact]
    public void PackedTable_LoadsAsTheSameViewAsItsCube_FasterAndHashChecked()
    {
        using var temp = TestDirectory.Create();
        const int size = 65;
        var cube = Cube(size, (r, g, b) => (MathF.Sqrt(r) * 0.9f + b * 0.1f, g * g, 1f - (r + g + b) / 3f * 0.999f));
        var cubeBytes = Encoding.ASCII.GetBytes(cube);
        var fromCube = OcioViewTransform.FromCube(new StringReader(cube), Identity, "Test view");
        var packed = Packed(size, OcioViewTransform.ParseCube(new StringReader(cube)).Table);
        StageView(temp.Path, packed);

        var loaded = OcioViewTransform.TryLoad(temp.Path)!;

        Assert.Equal((size, "Test view"), (loaded.Size, loaded.View));
        Assert.Equal(16 + size * size * size * 6, packed.Length);
        // A 16-bit float keeps 11 bits below 1.0, so no value moves by more than 1/4096.
        for (var step = 0; step <= 40; step++)
        {
            var (red, green, blue) = (0.0002f * MathF.Pow(1.4f, step), 0.02f * step, 4f / (step + 1));
            var (r, g, b) = (red, green, blue);
            fromCube.Map(ref red, ref green, ref blue);
            loaded.Map(ref r, ref g, ref b);
            Assert.InRange(Math.Max(Math.Abs(red - r), Math.Max(Math.Abs(green - g), Math.Abs(blue - b))), 0f, 1f / 4096 + 1e-6f);
        }

        var asText = BestMilliseconds(() => OcioViewTransform.ParseCube(new StreamReader(new MemoryStream(cubeBytes))));
        var asPacked = BestMilliseconds(() => OcioViewTransform.ParsePacked(packed));
        Assert.True(asPacked * 4 < asText, $"packed {asPacked:F1} ms, text {asText:F1} ms");

        // A changed byte fails the hash; a table cut short fails even when the manifest pins it.
        packed[^1] ^= 1;
        File.WriteAllBytes(Path.Combine(temp.Path, "view.lut3d"), packed);
        Assert.Contains("SHA-256", Assert.Throws<InvalidDataException>(() => OcioViewTransform.TryLoad(temp.Path)).Message, StringComparison.Ordinal);
        StageView(temp.Path, packed[..^6]);
        Assert.Contains("entries", Assert.Throws<InvalidDataException>(() => OcioViewTransform.TryLoad(temp.Path)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void StagedView_IsAPackedTableThatLoadsInUnder50Milliseconds()
    {
        var bundle = Path.Combine(AppContext.BaseDirectory, OcioViewTransform.BundleFolder);
        var manifestPath = Path.Combine(bundle, OcioViewTransform.ManifestFileName);
        Assert.SkipUnless(File.Exists(manifestPath), $"No OpenColorIO view is staged in {bundle}; run scripts/Prepare-OcioLuts.ps1.");
        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var lut = manifest.RootElement.GetProperty("lut").GetString()!;
        Assert.SkipUnless(lut.EndsWith(".lut3d", StringComparison.Ordinal), "The staged view predates packed tables; rerun scripts/Prepare-OcioLuts.ps1 -Force.");

        // Processor time on this thread, over enough loads to outweigh the clock's 15.6 ms tick. The
        // wall clock said 57 ms for a 16 ms load while a benchmark held the same cores.
        const int loads = 20;
        OcioViewTransform? view = null;
        var best = BestMilliseconds(() => view = OcioViewTransform.TryLoad(bundle), runs: 5);
        var before = ThreadProcessorMilliseconds();
        for (var load = 0; load < loads; load++)
            view = OcioViewTransform.TryLoad(bundle);
        var each = (ThreadProcessorMilliseconds() - before) / loads;

        Assert.Equal(manifest.RootElement.GetProperty("cubeSize").GetInt32(), view!.Size);
        Assert.Equal(16L + (long)view.Size * view.Size * view.Size * 6, new FileInfo(Path.Combine(bundle, lut)).Length);
        var timings = Environment.GetEnvironmentVariable("IMAGES_OCIO_TIMINGS");
        if (!string.IsNullOrWhiteSpace(timings))
            File.AppendAllText(timings, $"staged view load: best of 5 {best:F1} ms, {each:F1} ms of processor time, {view.Size} points\n");
        Assert.True(each < 50, $"The staged view took {each:F1} ms of processor time to load.");
    }

    private static double ThreadProcessorMilliseconds()
    {
        Assert.True(GetThreadTimes(GetCurrentThread(), out _, out _, out var kernel, out var user));
        return (kernel + user) / 10_000d;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetThreadTimes(IntPtr thread, out long creation, out long exit, out long kernel, out long user);

    private static void StageView(string folder, byte[] packed)
    {
        File.WriteAllBytes(Path.Combine(folder, "view.lut3d"), packed);
        File.WriteAllText(Path.Combine(folder, OcioViewTransform.ManifestFileName), JsonSerializer.Serialize(new
        {
            inputSpace = "ACEScct",
            view = "Test view",
            lut = "view.lut3d",
            lutSha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(packed)),
            sceneToInputMatrix = Identity,
        }));
    }

    // The packed layout, written the way the staging script writes it.
    private static byte[] Packed(int size, float[] table)
    {
        var bytes = new byte[16 + table.Length * 2];
        "IMGLUT3D"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), (uint)size);
        for (var index = 0; index < table.Length; index++)
            BinaryPrimitives.WriteHalfLittleEndian(bytes.AsSpan(16 + index * 2), (Half)table[index]);
        return bytes;
    }

    private static double BestMilliseconds(Action action, int runs = 3)
    {
        var best = double.MaxValue;
        for (var run = 0; run < runs; run++)
        {
            var clock = Stopwatch.StartNew();
            action();
            best = Math.Min(best, clock.Elapsed.TotalMilliseconds);
        }

        return best;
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
