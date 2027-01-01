using System.IO;
using System.Xml.Linq;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class NonDestructiveEditServiceTests
{
    [Fact]
    public void AppendOperation_WritesJsonEditStackInsideExistingXmpSidecar()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImage(temp.Path, "source.png", 8, 4);
        File.WriteAllText(
            source + ".xmp",
            """
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:dc="http://purl.org/dc/elements/1.1/">
                <rdf:Description>
                  <dc:subject>
                    <rdf:Bag><rdf:li>keep-this-tag</rdf:li></rdf:Bag>
                  </dc:subject>
                </rdf:Description>
              </rdf:RDF>
            </x:xmpmeta>
            """);

        var service = new NonDestructiveEditService();
        var result = service.AppendOperation(
            source,
            "crop",
            new Dictionary<string, string>
            {
                ["x"] = "1",
                ["y"] = "1",
                ["width"] = "4",
                ["height"] = "2"
            },
            "Test crop");

        Assert.True(result.Success);
        var snapshot = service.LoadSnapshot(source);
        var operation = Assert.Single(snapshot.Operations);
        Assert.Equal("crop", operation.Kind);
        Assert.Equal("4", operation.Parameters["width"]);

        var document = XDocument.Load(source + ".xmp");
        Assert.Contains(
            document.Descendants().Select(element => element.Value),
            value => value.Contains("keep-this-tag", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            document.Descendants().Select(element => element.Name.LocalName),
            name => name.Equals("EditStack", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AStraightenAndItsCrop_ReopenFromTheSidecarToTheSamePicture_WithNoBlankCorners()
    {
        using var temp = TestDirectory.Create();
        var source = Path.Combine(temp.Path, "horizon.png");
        using (var picture = new MagickImage(MagickColors.Red, 400, 300))
            picture.Write(source);

        // A crop of the right half of the straightened frame.
        var kept = StraightenGeometry.ToKept(new PixelSelection(200, 0, 200, 300), 400, 300, 2.5);
        var service = new NonDestructiveEditService();
        Assert.True(service.AppendOperation(source, "straighten", new Dictionary<string, string> { ["degrees"] = "2.5" }, "Straighten").Success);
        Assert.True(service.AppendOperation(source, "crop", CropSelectionService.ToEditParameters(kept), "Crop").Success);

        var reopened = new NonDestructiveEditService().LoadSnapshot(source).Operations;
        Assert.Equal(["straighten", "crop"], reopened.Select(operation => operation.Kind));
        using var first = new MagickImage(source);
        using var second = new MagickImage(source);
        NonDestructiveEditService.ApplyOperations(first, reopened);
        NonDestructiveEditService.ApplyOperations(second, reopened);

        Assert.Equal((kept.Width, kept.Height), ((int)first.Width, (int)first.Height));
        Assert.Equal(0, first.Compare(second, ErrorMetric.Absolute));
        // Every corner is the red picture, none the clear canvas the turn leaves around it.
        using var pixels = first.GetPixels();
        foreach (var (x, y) in new[] { (0, 0), (kept.Width - 1, 0), (0, kept.Height - 1), (kept.Width - 1, kept.Height - 1) })
        {
            var color = pixels.GetPixel(x, y).ToColor()!;
            Assert.True(color.A >= Quantum.Max * 0.99 && color.R >= Quantum.Max * 0.99 && color.G <= Quantum.Max * 0.01, $"corner {x},{y} is {color}");
        }
    }

    [Theory]
    [InlineData("100000", "100000", "false")]
    [InlineData("9000", "8000", "true")]
    public void ApplyOperations_RefusesAResizeLargerThanTheLimit(string width, string height, string ignoreAspectRatio)
    {
        using var image = new MagickImage(MagickColors.Red, 40, 30);
        var resize = new EditOperation("r", "resize", DateTimeOffset.UtcNow, true,
            new Dictionary<string, string> { ["width"] = width, ["height"] = height, ["ignoreAspectRatio"] = ignoreAspectRatio });

        Assert.Throws<EditStackLimitException>(() => NonDestructiveEditService.ApplyOperations(image, [resize]));
        Assert.Equal((40u, 30u), (image.Width, image.Height));
    }

    // V140-342: each perspective step may grow each side four times, so two in a row pass 64 MP.
    [Fact]
    public void ApplyOperations_RefusesPerspectiveStepsThatTogetherPassTheLimit()
    {
        using var image = new MagickImage(MagickColors.Red, 600, 450);
        var grow = new EditOperation("p", "perspective", DateTimeOffset.UtcNow, true,
            new Dictionary<string, string> { ["outputWidth"] = "1000000", ["outputHeight"] = "1000000", ["topLeftX"] = "1" });

        var refused = Assert.Throws<EditStackLimitException>(() => NonDestructiveEditService.ApplyOperations(image, [grow, grow]));

        Assert.Contains("64-megapixel", refused.Message, StringComparison.Ordinal);
        // The first step ran, to four times each side; the second was refused before the distort.
        Assert.Equal((2400u, 1800u), (image.Width, image.Height));
    }

    [Fact]
    public void ApplyOperations_RefusesANonFiniteAngle_AndMoreThan256Steps()
    {
        using var image = new MagickImage(MagickColors.Red, 40, 30);
        var nan = new EditOperation("r", "rotate", DateTimeOffset.UtcNow, true, new Dictionary<string, string> { ["degrees"] = "NaN" });
        var flip = new EditOperation("f", "flip-horizontal", DateTimeOffset.UtcNow, true, new Dictionary<string, string>());
        var off = flip with { Enabled = false };

        Assert.Throws<EditStackLimitException>(() => NonDestructiveEditService.ApplyOperations(image, [nan]));
        Assert.Throws<EditStackLimitException>(() => NonDestructiveEditService.ApplyOperations(image, Enumerable.Repeat(flip, 257)));
        // Turned-off steps don't count.
        NonDestructiveEditService.ApplyOperations(image, [.. Enumerable.Repeat(flip, 256), .. Enumerable.Repeat(off, 50)]);
        Assert.Equal((40u, 30u), (image.Width, image.Height));
    }

    [Fact]
    public void ApplyOperations_AllowsAResizeWithinTheLimit()
    {
        using var image = new MagickImage(MagickColors.Red, 40, 30);
        var resize = new EditOperation("r", "resize", DateTimeOffset.UtcNow, true,
            new Dictionary<string, string> { ["width"] = "80", ["height"] = "60" });

        NonDestructiveEditService.ApplyOperations(image, [resize]);

        Assert.Equal((80u, 60u), (image.Width, image.Height));
    }

    // V140-312: a Redact box after a crop at (5,3), and after a turn too, covers whole 16x16 blocks of
    // the 4:2:0 source, counted from the source's corner rather than the cropped picture's.
    [Theory]
    [InlineData(false, 11, 13, 27, 29)]
    [InlineData(true, 11, 11, 27, 27)]
    public void ApplyOperations_RedactAfterACrop_CoversWholeBlocksOfTheSourceJpeg(bool turn, int left, int top, int right, int bottom)
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "420.jpg");
        using (var source = ExportEncoderServiceTests.SolidImage(64, 64))
        {
            source.Settings.SetDefine(MagickFormat.Jpeg, "sampling-factor", "4:2:0");
            source.Write(path, MagickFormat.Jpeg);
        }

        var operations = new List<EditOperation>
        {
            new("c", "crop", DateTimeOffset.UtcNow, true, new Dictionary<string, string> { ["x"] = "5", ["y"] = "3", ["width"] = "50", ["height"] = "40" })
        };
        if (turn)
            operations.Add(new("t", "rotate", DateTimeOffset.UtcNow, true, new Dictionary<string, string> { ["degrees"] = "90" }));
        // Placed on the unedited source (V140-319) at 20..24 x 20..24, inside the source block 16..32 x 16..32.
        var box = new ImageAnnotationItem(ImageAnnotationKind.Redact, 20, 20, 4, 4, 0, 0, "", 1, "#F38BA8", 4, 28, []);
        operations.Add(new("a", "annotation", DateTimeOffset.UtcNow, true,
            new ImageAnnotationPlan([box]) { RedactBlockSize = ImageAnnotationService.RedactBlockSizeFor(path) }.ToEditParameters()));

        using var image = MagickSafeReader.Read(path);
        NonDestructiveEditService.ApplyOperations(image, operations);

        using var pixels = image.GetPixels();
        for (var y = 0; y < (int)image.Height; y++)
        {
            for (var x = 0; x < (int)image.Width; x++)
            {
                var color = pixels.GetPixel(x, y).ToColor()!;
                var black = color.R == 0 && color.G == 0 && color.B == 0;
                Assert.True(black == (x >= left && x < right && y >= top && y < bottom), $"({x},{y}) is {color}");
            }
        }
    }

    // V140-319: the Annotations window places annotations on the unedited picture, so a rectangle at
    // 40..60 x 20..40 on a 100x80 photo whose edits already halve it lands at 20..30 x 10..20 of the
    // saved picture, on the same content, and not at 40..60 x 20..40 of the smaller picture.
    [Fact]
    public void ApplyOperations_AnnotationAfterAResizeToHalf_LandsOnTheSameContent()
    {
        var rectangle = new ImageAnnotationItem(ImageAnnotationKind.Rectangle, 40, 20, 20, 20, 0, 0, "", 1, "#FF0000", 4, 28, []);
        var operations = new List<EditOperation>
        {
            new("r", "resize", DateTimeOffset.UtcNow, true, new Dictionary<string, string> { ["width"] = "50", ["height"] = "40" }),
            new("a", "annotation", DateTimeOffset.UtcNow, true, ImageAnnotationService.ToEditParameters([rectangle]))
        };

        using var image = ExportEncoderServiceTests.SolidImage(100, 80);
        NonDestructiveEditService.ApplyOperations(image, operations);

        Assert.Equal((50u, 40u), (image.Width, image.Height));
        using var pixels = image.GetPixels();
        bool IsRed(int x, int y) => pixels.GetPixel(x, y).ToColor()!.ToByteArray() is var color && color[0] > 180 && color[1] < 100;
        Assert.True(IsRed(25, 10), "top edge");
        Assert.True(IsRed(20, 15), "left edge");
        Assert.True(IsRed(30, 15), "right edge");
        Assert.True(IsRed(25, 20), "bottom edge");
        Assert.False(IsRed(25, 15), "inside");
        Assert.False(IsRed(40, 30), "where the unmoved box's left edge would be");
        Assert.False(IsRed(45, 20), "where the unmoved box's top edge would be");
    }

    // V140-318: a 4:2:0 JPEG stored 48 wide and 40 high with orientation 6 is 40 wide and 48 high
    // upright. Its stored rows 16..32 are the upright columns 8..24 (40 isn't a whole number of 16-pixel
    // blocks), so a box at upright 10..14 x 20..24 covers upright 8..24 x 16..32 in the saved copy.
    [Fact]
    public void Save_RedactOnAJpegTurnedByItsOrientation_CoversWholeBlocksOfTheStoredPicture()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "turned.jpg");
        using (var stored = ExportEncoderServiceTests.SolidImage(48, 40))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            stored.SetProfile(exif);
            stored.Orientation = ImageMagick.Orientation.RightTop;
            stored.Settings.SetDefine(MagickFormat.Jpeg, "sampling-factor", "4:2:0");
            stored.Write(path, MagickFormat.Jpeg);
        }

        var box = new ImageAnnotationItem(ImageAnnotationKind.Redact, 10, 20, 4, 4, 0, 0, "", 1, "#F38BA8", 4, 28, []);
        var annotation = new EditOperation("a", "annotation", DateTimeOffset.UtcNow, true,
            new ImageAnnotationPlan([box]) { RedactBlockSize = ImageAnnotationService.RedactBlockSizeFor(path) }.ToEditParameters());
        var saved = ImageExportService.Save(path, Path.Combine(temp.Path, "saved.png"), [annotation]);

        using var image = new MagickImage(saved);
        Assert.Equal((40u, 48u), (image.Width, image.Height));
        using var pixels = image.GetPixels();
        for (var y = 0; y < (int)image.Height; y++)
        {
            for (var x = 0; x < (int)image.Width; x++)
            {
                var color = pixels.GetPixel(x, y).ToColor()!;
                var black = color.R == 0 && color.G == 0 && color.B == 0;
                Assert.True(black == (x >= 8 && x < 24 && y >= 16 && y < 32), $"({x},{y}) is {color}");
            }
        }

        // V140-367: the edit preview, made from the upright decoded picture, covers the same blocks.
        var upright = System.Windows.Media.Imaging.BitmapSource.Create(
            40, 48, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null,
            Enumerable.Repeat((byte)0xC0, 40 * 48 * 4).ToArray(), 40 * 4);
        var preview = new System.Windows.Media.Imaging.FormatConvertedBitmap(
            ImageExportService.RenderPreview(upright, [annotation], path), System.Windows.Media.PixelFormats.Bgra32, null, 0);
        Assert.Equal((40, 48), (preview.PixelWidth, preview.PixelHeight));
        var shown = new byte[40 * 48 * 4];
        preview.CopyPixels(shown, 40 * 4, 0);
        for (var y = 0; y < 48; y++)
        {
            for (var x = 0; x < 40; x++)
            {
                var offset = (y * 40 + x) * 4;
                var black = shown[offset] == 0 && shown[offset + 1] == 0 && shown[offset + 2] == 0;
                Assert.True(black == (x >= 8 && x < 24 && y >= 16 && y < 32), $"preview ({x},{y})");
            }
        }
    }

    // V140-367: a Redact box placed on a red square of the unedited photo still covers that square
    // in the saved copy after a perspective fix or a straighten moved it.
    [Theory]
    [InlineData("perspective")]
    [InlineData("straighten")]
    public void Save_RedactAfterAPerspectiveFixOrStraighten_CoversTheContentItWasPlacedOn(string kind)
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "keystone.png");
        using (var source = new MagickImage(MagickColors.Gray, 80, 60))
        {
            new ImageMagick.Drawing.Drawables().FillColor(MagickColors.Red).Rectangle(40, 30, 45, 35).Draw(source);
            source.Write(path, MagickFormat.Png);
        }

        var step = kind == "perspective"
            ? new EditOperation("p", "perspective", DateTimeOffset.UtcNow, true, PerspectiveCorrectionService.CreateFromCorners(
                new PerspectivePoint(10, 8), new PerspectivePoint(70, 2), new PerspectivePoint(78, 58), new PerspectivePoint(4, 52), 80, 60).ToEditParameters())
            : new EditOperation("s", "straighten", DateTimeOffset.UtcNow, true, new Dictionary<string, string> { ["degrees"] = "8" });
        var box = new ImageAnnotationItem(ImageAnnotationKind.Redact, 38, 28, 10, 10, 0, 0, "", 1, "#F38BA8", 4, 28, []);
        var annotation = new EditOperation("a", "annotation", DateTimeOffset.UtcNow, true,
            new ImageAnnotationPlan([box]) { RedactBlockSize = ImageAnnotationService.RedactBlockSizeFor(path) }.ToEditParameters());

        var saved = ImageExportService.Save(path, Path.Combine(temp.Path, "saved.png"), [step, annotation]);

        using var image = new MagickImage(saved);
        using var pixels = image.GetPixels();
        var (red, black) = (0, 0);
        for (var y = 0; y < (int)image.Height; y++)
        {
            for (var x = 0; x < (int)image.Width; x++)
            {
                var color = pixels.GetPixel(x, y).ToColor()!;
                var (r, g, b) = (Level(color.R), Level(color.G), Level(color.B));
                red += r > 0.8 && g < 0.3 && b < 0.3 ? 1 : 0;
                // The corners a perspective fix or straighten leaves empty are transparent, not black.
                black += r == 0 && g == 0 && b == 0 && Level(color.A) > 0.99 ? 1 : 0;
            }
        }

        Assert.Equal(0, red);
        Assert.InRange(black, 36, 40 * 40);

        static double Level(double channel) => channel / Quantum.Max;
    }

    // V140-376: the Annotations window shows the cropped picture, so a Redact box drawn over the red
    // square there is stored on the unedited photo and still covers that square in the saved copy.
    [Fact]
    public void AnnotationsDrawnOnACroppedPreview_LandOnTheSameContentInTheSave()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "wide.png");
        using (var source = new MagickImage(MagickColors.Gray, 80, 60))
        {
            new ImageMagick.Drawing.Drawables().FillColor(MagickColors.Red).Rectangle(60, 30, 65, 35).Draw(source);
            source.Write(path, MagickFormat.Png);
        }

        var crop = new EditOperation("c", "crop", DateTimeOffset.UtcNow, true, new Dictionary<string, string>
        {
            ["x"] = "40", ["y"] = "0", ["width"] = "40", ["height"] = "60"
        });
        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(
            80, 60, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null,
            Enumerable.Repeat((byte)0x80, 80 * 60 * 4).ToArray(), 80 * 4);
        var preview = ImageExportService.RenderPreview(bitmap, [crop], path, out var map);

        Assert.Equal((40, 60), (preview.PixelWidth, preview.PixelHeight));
        Assert.NotNull(map);
        Assert.True(map.CanMap);
        // Drawn at x 18 on the right half, which is x 58 on the whole photo.
        var drawn = new ImageAnnotationItem(ImageAnnotationKind.Redact, 18, 28, 10, 10, 0, 0, "", 1, "#F38BA8", 4, 28, []);
        var stored = Assert.Single(ImageAnnotationService.MapToSource([drawn], map));
        Assert.Equal((58d, 28d, 10d, 10d), (Math.Round(stored.X, 3), Math.Round(stored.Y, 3), Math.Round(stored.Width, 3), Math.Round(stored.Height, 3)));

        var annotation = new EditOperation("a", "annotation", DateTimeOffset.UtcNow, true,
            new ImageAnnotationPlan([stored]) { RedactBlockSize = ImageAnnotationService.RedactBlockSizeFor(path) }.ToEditParameters());
        var saved = ImageExportService.Save(path, Path.Combine(temp.Path, "saved.png"), [crop, annotation]);

        using var image = new MagickImage(saved);
        Assert.Equal((40u, 60u), (image.Width, image.Height));
        using var pixels = image.GetPixels();
        var (red, black) = (0, 0);
        for (var y = 0; y < (int)image.Height; y++)
        {
            for (var x = 0; x < (int)image.Width; x++)
            {
                var color = pixels.GetPixel(x, y).ToColor()!;
                var (r, g, b) = (color.R / (double)Quantum.Max, color.G / (double)Quantum.Max, color.B / (double)Quantum.Max);
                red += r > 0.8 && g < 0.3 && b < 0.3 ? 1 : 0;
                black += r == 0 && g == 0 && b == 0 ? 1 : 0;
            }
        }

        Assert.Equal(0, red);
        // Redact snaps to whole blocks, so the cover can grow past the box but never fills the picture.
        Assert.InRange(black, 36, 24 * 24);
    }

    // V140-309: a sidecar asking for more retouch strokes, red-eye marks, annotations or pen points than
    // the cap is refused whole, as brush strokes are, so the viewer shows the picture unedited.
    [Theory]
    [InlineData("retouch", RetouchBrushService.MaxStrokes)]
    [InlineData("red-eye", RedEyeCorrectionService.MaxMarks)]
    [InlineData("annotation", ImageAnnotationService.MaxItems)]
    [InlineData("pen", ImageAnnotationService.MaxPoints)]
    public void ApplyOperations_RefusesMoreRetouchStrokesRedEyeMarksOrAnnotationsThanTheLimit(string kind, int limit)
    {
        static EditOperation Stack(string kind, int count) => kind switch
        {
            "retouch" => new EditOperation("e", "retouch", DateTimeOffset.UtcNow, true, RetouchBrushService.ToEditParameters(
                Enumerable.Range(0, count).Select(index => new RetouchBrushStroke(index % 30, 2, 20, 10, 4, 0.5, Heal: false)))),
            "red-eye" => new EditOperation("e", "red-eye", DateTimeOffset.UtcNow, true, RedEyeCorrectionService.ToEditParameters(
                Enumerable.Range(0, count).Select(index => new RedEyeCorrectionMark(index % 30, 10, 4, 0.5, 0.3)))),
            "annotation" => new EditOperation("e", "annotation", DateTimeOffset.UtcNow, true, new ImageAnnotationPlan(
                Enumerable.Range(0, count).Select(index => new ImageAnnotationItem(ImageAnnotationKind.Rectangle, index % 30, 2, 4, 4, 0, 0, "", 1, "#FFFFFF", 1, 12, [])).ToList()).ToEditParameters()),
            _ => new EditOperation("e", "annotation", DateTimeOffset.UtcNow, true, new ImageAnnotationPlan(
            [
                new ImageAnnotationItem(ImageAnnotationKind.Freehand, 0, 0, 0, 0, 0, 0, "", 1, "#FFFFFF", 1, 12,
                    Enumerable.Range(0, count).Select(index => new ImageAnnotationPoint(index % 40, index % 30)).ToList())
            ]).ToEditParameters())
        };
        static int Count(EditOperation operation) => operation.Kind switch
        {
            "retouch" => RetouchBrushService.FromParameters(operation.Parameters).Count,
            "red-eye" => RedEyeCorrectionService.FromParameters(operation.Parameters).Count,
            _ => ImageAnnotationService.FromParameters(operation.Parameters).Items.Sum(item => item.Kind == ImageAnnotationKind.Freehand ? item.Points.Count : 1)
        };

        Assert.Equal(limit, Count(Stack(kind, limit)));
        using (var normal = new MagickImage(MagickColors.Red, 40, 30))
            NonDestructiveEditService.ApplyOperations(normal, [Stack(kind, 3)]);

        using var image = new MagickImage(MagickColors.Red, 40, 30);
        using var original = image.Clone();
        var refused = Assert.Throws<EditStackLimitException>(() => NonDestructiveEditService.ApplyOperations(image, [Stack(kind, limit + 1)]));

        Assert.Contains((limit + 1).ToString("N0", System.Globalization.CultureInfo.CurrentCulture), refused.Message, StringComparison.Ordinal);
        Assert.Equal(0, image.Compare(original, ErrorMetric.Absolute));
    }

    [Fact]
    public void Export_AppliesEnabledOperationsAndWritesProvenanceSidecar()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImage(temp.Path, "source.png", 8, 4);
        var target = Path.Combine(temp.Path, "out", "export.jpg");
        var service = new NonDestructiveEditService();
        service.AppendOperation(
            source,
            "crop",
            new Dictionary<string, string>
            {
                ["x"] = "2",
                ["y"] = "1",
                ["width"] = "4",
                ["height"] = "2"
            });

        var result = service.Export(source, target);

        Assert.True(result.Success);
        Assert.Equal(1, result.AppliedOperationCount);
        Assert.True(File.Exists(result.OutputPath));
        Assert.True(File.Exists(result.ProvenanceSidecarPath));

        using var exported = new MagickImage(result.OutputPath);
        Assert.Equal((uint)4, exported.Width);
        Assert.Equal((uint)2, exported.Height);

        var provenance = XDocument.Load(result.ProvenanceSidecarPath).ToString();
        Assert.Contains("ExportProvenance", provenance, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("crop", provenance, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SourceSha256", provenance, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SetOperationEnabled_DisabledOperationsDoNotApplyOnExport()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImage(temp.Path, "source.png", 8, 4);
        var target = Path.Combine(temp.Path, "export.png");
        var service = new NonDestructiveEditService();
        var mutation = service.AppendOperation(
            source,
            "crop",
            new Dictionary<string, string>
            {
                ["x"] = "0",
                ["y"] = "0",
                ["width"] = "4",
                ["height"] = "2"
            });

        Assert.NotNull(mutation.Operation);
        service.SetOperationEnabled(source, mutation.Operation!.Id, enabled: false);

        var result = service.Export(source, target);

        Assert.True(result.Success);
        Assert.Equal(0, result.AppliedOperationCount);
        using var exported = new MagickImage(result.OutputPath);
        Assert.Equal((uint)8, exported.Width);
        Assert.Equal((uint)4, exported.Height);
    }

    [Fact]
    public void Export_AppliesAdjustmentOperation()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImage(temp.Path, "source.png", 8, 4);
        var baseline = ImageExportService.Save(
            source,
            Path.Combine(temp.Path, "baseline.png"),
            []);

        var service = new NonDestructiveEditService();
        var mutation = service.AppendOperation(
            source,
            "adjust",
            new ImageAdjustmentPlan(8, 94, 1.1, 18, 24, 120, 84).ToEditParameters());

        Assert.True(mutation.Success);

        var result = service.Export(source, Path.Combine(temp.Path, "adjusted.png"));

        Assert.True(result.Success);
        Assert.Equal(1, result.AppliedOperationCount);
        Assert.False(File.ReadAllBytes(baseline).SequenceEqual(File.ReadAllBytes(result.OutputPath)));

        var provenance = XDocument.Load(result.ProvenanceSidecarPath).ToString();
        Assert.Contains("adjust", provenance, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Export_AppliesEffectsOperation()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImage(temp.Path, "source.png", 32, 32);
        var baseline = ImageExportService.Save(
            source,
            Path.Combine(temp.Path, "baseline.png"),
            []);

        var service = new NonDestructiveEditService();
        var mutation = service.AppendOperation(
            source,
            "effects",
            new ImageEffectsPlan(35, 15, 90).ToEditParameters());

        Assert.True(mutation.Success);

        var result = service.Export(source, Path.Combine(temp.Path, "effects.png"));

        Assert.True(result.Success);
        Assert.Equal(1, result.AppliedOperationCount);
        Assert.False(File.ReadAllBytes(baseline).SequenceEqual(File.ReadAllBytes(result.OutputPath)));

        var provenance = XDocument.Load(result.ProvenanceSidecarPath).ToString();
        Assert.Contains("effects", provenance, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Export_AppliesAutoEnhanceOperation()
    {
        using var temp = TestDirectory.Create();
        var source = WriteRedEyeImage(temp.Path, "source.png");
        var baseline = ImageExportService.Save(
            source,
            Path.Combine(temp.Path, "baseline.png"),
            []);

        var service = new NonDestructiveEditService();
        var mutation = service.AppendOperation(
            source,
            "auto-enhance",
            ImageAutoEnhancePlan.Balanced.ToEditParameters());

        Assert.True(mutation.Success);

        var result = service.Export(source, Path.Combine(temp.Path, "enhanced.png"));

        Assert.True(result.Success);
        Assert.Equal(1, result.AppliedOperationCount);
        Assert.False(File.ReadAllBytes(baseline).SequenceEqual(File.ReadAllBytes(result.OutputPath)));

        var provenance = XDocument.Load(result.ProvenanceSidecarPath).ToString();
        Assert.Contains("auto-enhance", provenance, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Export_AppliesAnnotationOperation()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImage(temp.Path, "source.png", 32, 32);
        var baseline = ImageExportService.Save(
            source,
            Path.Combine(temp.Path, "baseline.png"),
            []);

        var service = new NonDestructiveEditService();
        var mutation = service.AppendOperation(
            source,
            "annotation",
            ImageAnnotationService.ToEditParameters(
            [
                new ImageAnnotationItem(ImageAnnotationKind.Rectangle, 4, 4, 20, 12, 0, 0, "", 1, "#F38BA8", 3, 24, [])
            ]));

        Assert.True(mutation.Success);

        var result = service.Export(source, Path.Combine(temp.Path, "annotated.png"));

        Assert.True(result.Success);
        Assert.Equal(1, result.AppliedOperationCount);
        Assert.False(File.ReadAllBytes(baseline).SequenceEqual(File.ReadAllBytes(result.OutputPath)));

        var provenance = XDocument.Load(result.ProvenanceSidecarPath).ToString();
        Assert.Contains("annotation", provenance, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Export_AppliesPerspectiveOperation()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImage(temp.Path, "source.png", 32, 32);
        var service = new NonDestructiveEditService();
        var mutation = service.AppendOperation(
            source,
            "perspective",
            new PerspectiveCorrectionPlan(
                new PerspectivePoint(4, 0),
                new PerspectivePoint(31, 4),
                new PerspectivePoint(28, 31),
                new PerspectivePoint(0, 28),
                OutputWidth: 24,
                OutputHeight: 26).ToEditParameters());

        Assert.True(mutation.Success);

        var result = service.Export(source, Path.Combine(temp.Path, "perspective.png"));

        Assert.True(result.Success);
        Assert.Equal(1, result.AppliedOperationCount);
        using var exported = new MagickImage(result.OutputPath);
        Assert.Equal((uint)24, exported.Width);
        Assert.Equal((uint)26, exported.Height);

        var provenance = XDocument.Load(result.ProvenanceSidecarPath).ToString();
        Assert.Contains("perspective", provenance, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Export_AppliesLocalExposureOperation()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImage(temp.Path, "source.png", 8, 4);
        var baseline = ImageExportService.Save(
            source,
            Path.Combine(temp.Path, "baseline.png"),
            []);

        var service = new NonDestructiveEditService();
        var mutation = service.AppendOperation(
            source,
            "local-exposure",
            LocalExposureBrushService.ToEditParameters(
                new[] { new LocalExposureBrushStroke(4, 2, 4, 0.65) }));

        Assert.True(mutation.Success);

        var result = service.Export(source, Path.Combine(temp.Path, "dodged.png"));

        Assert.True(result.Success);
        Assert.Equal(1, result.AppliedOperationCount);
        Assert.False(File.ReadAllBytes(baseline).SequenceEqual(File.ReadAllBytes(result.OutputPath)));

        var provenance = XDocument.Load(result.ProvenanceSidecarPath).ToString();
        Assert.Contains("local-exposure", provenance, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Export_AppliesRedEyeOperation()
    {
        using var temp = TestDirectory.Create();
        var source = WriteRedEyeImage(temp.Path, "source.png");
        var baseline = ImageExportService.Save(
            source,
            Path.Combine(temp.Path, "baseline.png"),
            []);

        var service = new NonDestructiveEditService();
        var mutation = service.AppendOperation(
            source,
            "red-eye",
            RedEyeCorrectionService.ToEditParameters(
                new[] { new RedEyeCorrectionMark(2, 2, 3, 1, 0.1) }));

        Assert.True(mutation.Success);

        var result = service.Export(source, Path.Combine(temp.Path, "red-eye-fixed.png"));

        Assert.True(result.Success);
        Assert.Equal(1, result.AppliedOperationCount);
        Assert.False(File.ReadAllBytes(baseline).SequenceEqual(File.ReadAllBytes(result.OutputPath)));

        var provenance = XDocument.Load(result.ProvenanceSidecarPath).ToString();
        Assert.Contains("red-eye", provenance, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Export_AppliesRetouchOperation()
    {
        using var temp = TestDirectory.Create();
        var source = WriteRetouchImage(temp.Path, "source.png");
        var baseline = ImageExportService.Save(
            source,
            Path.Combine(temp.Path, "baseline.png"),
            []);

        var service = new NonDestructiveEditService();
        var mutation = service.AppendOperation(
            source,
            "retouch",
            RetouchBrushService.ToEditParameters(
                new[] { new RetouchBrushStroke(2, 2, 6, 6, 4, 1, Heal: false) }));

        Assert.True(mutation.Success);

        var result = service.Export(source, Path.Combine(temp.Path, "retouched.png"));

        Assert.True(result.Success);
        Assert.Equal(1, result.AppliedOperationCount);
        Assert.False(File.ReadAllBytes(baseline).SequenceEqual(File.ReadAllBytes(result.OutputPath)));

        var provenance = XDocument.Load(result.ProvenanceSidecarPath).ToString();
        Assert.Contains("retouch", provenance, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CreateVirtualCopy_ForksOperationsWithoutDuplicatingPixels()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImage(temp.Path, "source.png", 8, 4);
        var service = new NonDestructiveEditService();
        service.AppendOperation(
            source,
            "resize",
            new Dictionary<string, string>
            {
                ["width"] = "4",
                ["height"] = "2"
            });

        var copy = service.CreateVirtualCopy(source, "Small proof");

        Assert.True(copy.Success);
        Assert.NotNull(copy.VirtualCopy);
        var snapshot = service.LoadSnapshot(source);
        var virtualCopy = Assert.Single(snapshot.VirtualCopies);
        Assert.Equal("Small proof", virtualCopy.Name);
        Assert.Single(virtualCopy.Operations);
        Assert.True(File.Exists(source));
        Assert.Single(Directory.EnumerateFiles(temp.Path, "*.png"));
    }

    private static string WriteImage(string folder, string name, uint width, uint height)
    {
        var path = Path.Combine(folder, name);
        using var image = new MagickImage(MagickColors.Red, width, height)
        {
            Format = MagickFormat.Png
        };
        image.Write(path);
        return path;
    }

    private static string WriteRedEyeImage(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        var pixels = new byte[5 * 5 * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = 28;
            pixels[index + 1] = 28;
            pixels[index + 2] = 28;
            pixels[index + 3] = 255;
        }

        var centerIndex = ((2 * 5) + 2) * 4;
        pixels[centerIndex] = 240;
        pixels[centerIndex + 1] = 22;
        pixels[centerIndex + 2] = 22;

        using var image = new MagickImage(MagickColors.Black, 5, 5)
        {
            Format = MagickFormat.Png
        };
        image.ImportPixels(pixels, new PixelImportSettings(5, 5, StorageType.Char, PixelMapping.RGBA));
        image.Write(path);
        return path;
    }

    private static string WriteRetouchImage(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        var pixels = new byte[9 * 9 * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = 20;
            pixels[index + 1] = 40;
            pixels[index + 2] = 180;
            pixels[index + 3] = 255;
        }

        var sourceIndex = ((2 * 9) + 2) * 4;
        pixels[sourceIndex] = 220;
        pixels[sourceIndex + 1] = 80;
        pixels[sourceIndex + 2] = 40;

        using var image = new MagickImage(MagickColors.Black, 9, 9)
        {
            Format = MagickFormat.Png
        };
        image.ImportPixels(pixels, new PixelImportSettings(9, 9, StorageType.Char, PixelMapping.RGBA));
        image.Write(path);
        return path;
    }

    [Theory]
    [InlineData("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF")]
    [InlineData("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description><images:EditStack xmlns:images=\"https://github.com/SysAdminDoc/Images/ns/edit/1.0/\">{\"SchemaVersion\":2,\"Operations\":[</images:EditStack></rdf:Description></rdf:RDF></x:xmpmeta>")]
    public void AppendOperation_KeepsADamagedSidecarBeforeStartingANewOne(string damaged)
    {
        using var temp = TestDirectory.Create();
        var source = WriteImage(temp.Path, "source.png", 8, 4);
        File.WriteAllText(source + ".xmp", damaged);
        var service = new NonDestructiveEditService();
        var kept = new List<string>();
        service.DamagedSidecarKept += kept.Add;

        var result = service.AppendOperation(source, "rotate", new Dictionary<string, string> { ["degrees"] = "90" });

        Assert.True(result.Success, result.Message);
        Assert.Equal(damaged, File.ReadAllText(source + ".xmp.bak"));
        Assert.Equal("source.png.xmp.bak", Assert.Single(kept));
        Assert.Single(service.LoadSnapshot(source).Operations);
    }

    [Fact]
    public void AppendOperation_LeavesALockedSidecarAlone()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImage(temp.Path, "source.png", 8, 4);
        var service = new NonDestructiveEditService();
        Assert.True(service.AppendOperation(source, "rotate", new Dictionary<string, string> { ["degrees"] = "90" }).Success);
        var before = File.ReadAllBytes(source + ".xmp");

        EditStackMutationResult result;
        using (new FileStream(source + ".xmp", FileMode.Open, FileAccess.Read, FileShare.None))
            result = service.AppendOperation(source, "rotate", new Dictionary<string, string> { ["degrees"] = "180" });

        Assert.False(result.Success);
        Assert.Equal(before, File.ReadAllBytes(source + ".xmp"));
        Assert.False(File.Exists(source + ".xmp.bak"));
    }

    [Fact]
    public void ARawFilesStemSidecar_AppliesItsEditStackToTheRawOnly_NotToItsJpegTwin()
    {
        using var temp = TestDirectory.Create();
        var donor = WriteImage(temp.Path, "donor.png", 8, 4);
        var service = new NonDestructiveEditService();
        Assert.True(service.AppendOperation(donor, "rotate", new Dictionary<string, string> { ["degrees"] = "90" }).Success);
        File.Move(donor + ".xmp", Path.Combine(temp.Path, "photo.xmp"));
        var raw = Path.Combine(temp.Path, "photo.cr3");
        var jpeg = Path.Combine(temp.Path, "photo.jpg");
        File.WriteAllBytes(raw, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70]);
        File.Copy(donor, jpeg);

        Assert.Equal("rotate", Assert.Single(service.LoadSnapshot(raw).Operations).Kind);
        Assert.NotEqual("", NonDestructiveEditService.DisplayToken(raw));
        Assert.Empty(service.LoadSnapshot(jpeg).Operations);
        Assert.Equal("", NonDestructiveEditService.DisplayToken(jpeg));
    }
}
