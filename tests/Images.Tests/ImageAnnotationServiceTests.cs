using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class ImageAnnotationServiceTests
{
    [Fact]
    public void ToEditParameters_RoundTripsThroughParser()
    {
        var items = new[]
        {
            new ImageAnnotationItem(
                ImageAnnotationKind.Rectangle,
                4,
                5,
                20,
                14,
                0,
                0,
                "",
                1,
                "#F38BA8",
                3,
                32,
                []),
            new ImageAnnotationItem(
                ImageAnnotationKind.Freehand,
                0,
                0,
                0,
                0,
                0,
                0,
                "",
                1,
                "#89B4FA",
                4,
                32,
                [new ImageAnnotationPoint(1, 1), new ImageAnnotationPoint(8, 4)])
        };

        var parsed = ImageAnnotationService.FromParameters(ImageAnnotationService.ToEditParameters(items));

        Assert.Equal(2, parsed.Items.Count);
        Assert.Equal(ImageAnnotationKind.Rectangle, parsed.Items[0].Kind);
        Assert.Equal(ImageAnnotationKind.Freehand, parsed.Items[1].Kind);
        Assert.Equal(2, parsed.Items[1].Points.Count);
    }

    [Fact]
    public void Normalize_DropsEmptyItemsAndClampsStyle()
    {
        var normalized = ImageAnnotationService.Normalize(new ImageAnnotationPlan(
        [
            new ImageAnnotationItem(ImageAnnotationKind.Text, 1, 1, 0, 0, 0, 0, "", 1, "", 0, 0, []),
            new ImageAnnotationItem(ImageAnnotationKind.Arrow, 1, 1, 0, 0, 40, 40, "", 0, "", 500, 500, [])
        ]));

        var item = Assert.Single(normalized.Items);
        Assert.Equal(ImageAnnotationKind.Arrow, item.Kind);
        Assert.Equal(1, item.Number);
        Assert.Equal(80, item.StrokeWidth);
        Assert.Equal(220, item.FontSize);
        Assert.Equal("#F38BA8", item.Color);
    }

    [Fact]
    public void Apply_RendersMarkupAndRedactionItems()
    {
        using var image = new MagickImage(MagickColors.White, 96, 72);
        var before = image.ToByteArray(MagickFormat.Png);
        var plan = new ImageAnnotationPlan(
        [
            new ImageAnnotationItem(ImageAnnotationKind.Rectangle, 5, 5, 30, 20, 0, 0, "", 1, "#F38BA8", 4, 28, []),
            new ImageAnnotationItem(ImageAnnotationKind.Ellipse, 45, 5, 28, 20, 0, 0, "", 1, "#89B4FA", 4, 28, []),
            new ImageAnnotationItem(ImageAnnotationKind.Arrow, 8, 48, 0, 0, 58, 52, "", 1, "#A6E3A1", 5, 28, []),
            new ImageAnnotationItem(ImageAnnotationKind.Text, 8, 24, 0, 0, 0, 0, "OK", 1, "#111111", 4, 18, []),
            new ImageAnnotationItem(ImageAnnotationKind.Number, 78, 54, 0, 0, 0, 0, "", 3, "#F9E2AF", 3, 22, []),
            new ImageAnnotationItem(ImageAnnotationKind.Freehand, 0, 0, 0, 0, 0, 0, "", 1, "#89B4FA", 3, 28, [new ImageAnnotationPoint(4, 68), new ImageAnnotationPoint(20, 62), new ImageAnnotationPoint(44, 70)]),
            new ImageAnnotationItem(ImageAnnotationKind.Pixelate, 62, 26, 22, 16, 0, 0, "", 1, "#F38BA8", 3, 28, [])
        ]);

        ImageAnnotationService.Apply(image, plan);

        Assert.Equal((uint)96, image.Width);
        Assert.Equal((uint)72, image.Height);
        Assert.False(before.SequenceEqual(image.ToByteArray(MagickFormat.Png)));
    }

    // V140-267: a Redact box is opaque black and grows outward to whole 8x8 blocks.
    [Fact]
    public void Apply_Redact_FillsOpaqueBlackGrownToWhole8PixelBlocks()
    {
        using var image = ExportEncoderServiceTests.SolidImage(40, 32);
        var plan = new ImageAnnotationPlan([Redact(10, 9, 5, 4)]);

        ImageAnnotationService.Apply(image, plan);

        AssertBlack(image, 8, 8, 16, 16);
        AssertUntouched(image, 7, 8);
        AssertUntouched(image, 16, 15);
        AssertUntouched(image, 8, 7);
        AssertUntouched(image, 15, 16);
    }

    // V140-267: a chroma-subsampled JPEG mixes colour over 16x16 blocks, so the box grows to those.
    [Fact]
    public void Apply_Redact_GrowsTo16PixelBlocksForASubsampledJpegSource()
    {
        using var temp = TestDirectory.Create();
        var subsampled = WriteJpeg(temp.Path, "420.jpg", "4:2:0");
        var full = WriteJpeg(temp.Path, "444.jpg", "4:4:4");
        var png = Path.Combine(temp.Path, "photo.png");
        using (var source = ExportEncoderServiceTests.SolidImage(48, 48))
            source.Write(png, MagickFormat.Png);

        Assert.Equal(16, ImageAnnotationService.RedactBlockSizeFor(subsampled));
        Assert.Equal(8, ImageAnnotationService.RedactBlockSizeFor(full));
        Assert.Equal(8, ImageAnnotationService.RedactBlockSizeFor(png));
        Assert.Equal(8, ImageAnnotationService.RedactBlockSizeFor(Path.Combine(temp.Path, "gone.jpg")));

        using var image = ExportEncoderServiceTests.SolidImage(48, 48);
        var plan = new ImageAnnotationPlan([Redact(18, 18, 4, 4)]) { RedactBlockSize = ImageAnnotationService.RedactBlockSizeFor(subsampled) };
        ImageAnnotationService.Apply(image, ImageAnnotationService.FromParameters(plan.ToEditParameters()));

        AssertBlack(image, 16, 16, 32, 32);
        AssertUntouched(image, 15, 16);
        AssertUntouched(image, 32, 16);
        AssertUntouched(image, 16, 32);

        // A picture read straight from the subsampled JPEG grows to 16 even when the plan says 8.
        using var decoded = new MagickImage(subsampled);
        ImageAnnotationService.Apply(decoded, new ImageAnnotationPlan([Redact(18, 18, 4, 4)]));
        AssertBlack(decoded, 16, 16, 32, 32);
    }

    [Fact]
    public void ContainsRedaction_LooksOnlyAtEnabledAnnotationEdits()
    {
        var redacted = new ImageAnnotationPlan([Redact(1, 1, 4, 4)]).ToEditParameters();
        var boxed = ImageAnnotationService.ToEditParameters([
            new ImageAnnotationItem(ImageAnnotationKind.Rectangle, 1, 1, 4, 4, 0, 0, "", 1, "#F38BA8", 3, 28, [])]);

        Assert.True(ImageAnnotationService.ContainsRedaction([Operation(redacted)]));
        Assert.False(ImageAnnotationService.ContainsRedaction([Operation(redacted, enabled: false)]));
        Assert.False(ImageAnnotationService.ContainsRedaction([Operation(boxed)]));
        Assert.False(ImageAnnotationService.ContainsRedaction([Operation(redacted) with { Kind = "adjust" }]));
    }

    // V140-267: lossy WebP spreads hidden detail across the picture; lossless WebP doesn't.
    [Fact]
    public void IsLossyWebP_TellsLossyWebPFromLosslessAndOtherFormats()
    {
        using var temp = TestDirectory.Create();
        var lossy = Path.Combine(temp.Path, "lossy.webp");
        var lossless = Path.Combine(temp.Path, "lossless.webp");
        using (var image = ExportEncoderServiceTests.SolidImage(24, 16))
        {
            image.Write(lossy, MagickFormat.WebP);
            image.Settings.SetDefine(MagickFormat.WebP, "lossless", true);
            image.Write(lossless, MagickFormat.WebP);
        }

        Assert.True(ImageAnnotationService.IsLossyWebP(lossy));
        Assert.False(ImageAnnotationService.IsLossyWebP(lossless));
        Assert.False(ImageAnnotationService.IsLossyWebP(WriteJpeg(temp.Path, "photo.jpg", "4:2:0")));
        Assert.False(ImageAnnotationService.IsLossyWebP(Path.Combine(temp.Path, "gone.webp")));

        // Extended files: lossy data after an alpha chunk, and lossy data inside an animation frame.
        Assert.True(ImageAnnotationService.IsLossyWebP(WriteRiff(temp.Path, "alpha.webp", Chunk("VP8X", new byte[10]), Chunk("ALPH", new byte[3]), Chunk("VP8 ", new byte[4]))));
        Assert.True(ImageAnnotationService.IsLossyWebP(WriteRiff(temp.Path, "anim.webp", Chunk("VP8X", new byte[10]), Chunk("ANIM", new byte[6]), Chunk("ANMF", [.. new byte[16], .. Chunk("VP8 ", new byte[4])]))));
        Assert.False(ImageAnnotationService.IsLossyWebP(WriteRiff(temp.Path, "anim-lossless.webp", Chunk("VP8X", new byte[10]), Chunk("ANMF", [.. new byte[16], .. Chunk("VP8L", new byte[5])]))));
    }

    private static ImageAnnotationItem Redact(double x, double y, double width, double height)
        => new(ImageAnnotationKind.Redact, x, y, width, height, 0, 0, "", 1, "#F38BA8", 4, 28, []);

    private static EditOperation Operation(IReadOnlyDictionary<string, string> parameters, bool enabled = true)
        => new("annotation-1", "annotation", DateTimeOffset.UtcNow, enabled, parameters, "Annotations");

    private static string WriteJpeg(string folder, string name, string sampling)
    {
        var path = Path.Combine(folder, name);
        using var image = ExportEncoderServiceTests.SolidImage(48, 48);
        image.Settings.SetDefine(MagickFormat.Jpeg, "sampling-factor", sampling);
        image.Write(path, MagickFormat.Jpeg);
        return path;
    }

    private static byte[] Chunk(string fourCc, byte[] payload)
    {
        var size = BitConverter.GetBytes((uint)payload.Length);
        byte[] padding = payload.Length % 2 == 1 ? [0] : [];
        return [.. System.Text.Encoding.ASCII.GetBytes(fourCc), .. size, .. payload, .. padding];
    }

    private static string WriteRiff(string folder, string name, params byte[][] chunks)
    {
        byte[] body = [.. "WEBP"u8.ToArray(), .. chunks.SelectMany(chunk => chunk)];
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, [.. "RIFF"u8.ToArray(), .. BitConverter.GetBytes((uint)body.Length), .. body]);
        return path;
    }

    // Every pixel of [left, right) x [top, bottom) is opaque black.
    private static void AssertBlack(MagickImage image, int left, int top, int right, int bottom)
    {
        using var pixels = image.GetPixels();
        for (var y = top; y < bottom; y++)
        {
            for (var x = left; x < right; x++)
            {
                var color = pixels.GetPixel(x, y).ToColor()!;
                Assert.True(color.R == 0 && color.G == 0 && color.B == 0 && color.A == Quantum.Max, $"({x},{y}) is {color}");
            }
        }
    }

    private static void AssertUntouched(MagickImage image, int x, int y)
    {
        using var pixels = image.GetPixels();
        var color = pixels.GetPixel(x, y).ToColor()!;
        Assert.False(color.R == 0 && color.G == 0 && color.B == 0, $"({x},{y}) was covered");
    }
}
