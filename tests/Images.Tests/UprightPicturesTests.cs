using System.IO;
using System.Text.Json;
using System.Xml.Linq;
using ImageMagick;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

public sealed class UprightPicturesTests
{
    private static readonly XNamespace EditNamespace = "https://github.com/SysAdminDoc/Images/ns/edit/1.0/";

    public static TheoryData<string, int> EveryDirection
    {
        get
        {
            var data = new TheoryData<string, int>();
            foreach (var extension in new[] { ".jpg", ".png", ".tif", ".webp" })
                for (var orientation = 1; orientation <= 8; orientation++)
                    data.Add(extension, orientation);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(EveryDirection))]
    public void Viewer_ShowsThePhotoUpright(string extension, int orientation)
    {
        using var temp = TestDirectory.Create();
        var path = TurnedPhotos.Write(temp.Path, "photo" + extension, orientation);

        var loaded = ImageLoader.Load(path);

        TurnedPhotos.AssertUpright(loaded.Image);
        Assert.Equal(((int)TurnedPhotos.Width, (int)TurnedPhotos.Height), (loaded.PixelWidth, loaded.PixelHeight));
        TurnedPhotos.AssertUpright(ImageLoader.LoadPreviewImage(path));
        Assert.Equal(((int)TurnedPhotos.Width, (int)TurnedPhotos.Height), ImageLoader.QuickDimensions(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Viewer_ShowsJpegsUprightWithEitherDecoder(bool windowsDecoder)
    {
        using var temp = TestDirectory.Create();
        for (var orientation = 1; orientation <= 8; orientation++)
        {
            var path = TurnedPhotos.Write(temp.Path, $"photo{orientation}.jpg", orientation);

            var loaded = ImageLoader.LoadRasterBytes(
                File.ReadAllBytes(path), "photo.jpg", ".jpg", new WicJpegSecurityStatus(null, windowsDecoder));

            Assert.Equal(windowsDecoder, loaded.DecoderUsed == "WIC");
            TurnedPhotos.AssertUpright(loaded.Image);
        }
    }

    [Fact]
    public void Preview_IsShrunkAlongTheRightSide()
    {
        using var temp = TestDirectory.Create();
        var path = TurnedPhotos.Write(temp.Path, "photo.jpg", 6);

        var preview = Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(ImageLoader.LoadPreviewImage(path, 48));

        Assert.Equal((48, 32), (preview.PixelWidth, preview.PixelHeight));
    }

    [Theory]
    [MemberData(nameof(EveryDirection))]
    public void Thumbnail_IsUpright(string extension, int orientation)
    {
        using var temp = TestDirectory.Create();
        var path = TurnedPhotos.Write(temp.Path, "photo" + extension, orientation);
        var cache = new ThumbnailCache(Path.Combine(temp.Path, "thumbs"), ThumbnailCache.DefaultThumbSize, 1 << 20);

        var thumbnail = cache.GenerateAndCache(path);

        TurnedPhotos.AssertFileIsUpright(Assert.IsType<string>(thumbnail));
    }

    [Theory]
    [MemberData(nameof(EveryDirection))]
    public void Batch_WritesUprightFiles(string extension, int orientation)
    {
        using var temp = TestDirectory.Create();
        var path = TurnedPhotos.Write(temp.Path, "photo" + extension, orientation);

        foreach (var output in new[] { ".jpg", ".png", ".webp" })
        {
            var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "out" + output)).FullName;
            var result = new BatchProcessorService().Run([path], new BatchProcessorPreset("Convert", output, 95, 0, 0), folder, dryRun: false);

            Assert.Equal(1, result.SuccessCount);
            TurnedPhotos.AssertFileIsUpright(Assert.Single(Directory.EnumerateFiles(folder, "*" + output)));
        }
    }

    [Fact]
    public void Tiles_AreTurnedOnce()
    {
        using var temp = TestDirectory.Create();
        var path = TurnedPhotos.Write(temp.Path, "photo.jpg", 6);

        var pyramid = TileService.BuildPyramid(path, Path.Combine(temp.Path, "tiles"));

        Assert.Equal(((int)TurnedPhotos.Width, (int)TurnedPhotos.Height), (pyramid.SourceWidth, pyramid.SourceHeight));
        TurnedPhotos.AssertUpright(TileService.LoadTileBitmap(pyramid, new TileKey(pyramid.MaxLevel, 0, 0))!);
    }

    [Theory]
    [MemberData(nameof(EveryDirection))]
    public void Rotate_StartsFromWhatIsOnScreen(string extension, int orientation)
    {
        using var temp = TestDirectory.Create();
        var path = TurnedPhotos.Write(temp.Path, "photo" + extension, orientation);

        ImageExportService.Overwrite(path, [Operation("rotate", ("degrees", "90"))]);

        using (var rotated = new MagickImage(path))
        {
            Assert.Equal((TurnedPhotos.Height, TurnedPhotos.Width), (rotated.Width, rotated.Height));
        }

        // Three more quarter turns bring it back, and the tags may not add one.
        ImageExportService.Overwrite(path, [Operation("rotate", ("degrees", "270"))]);
        TurnedPhotos.AssertFileIsUpright(path);
    }

    [Theory]
    [MemberData(nameof(EveryDirection))]
    public void Crop_CutsWhatWasSelected(string extension, int orientation)
    {
        using var temp = TestDirectory.Create();
        var path = TurnedPhotos.Write(temp.Path, "photo" + extension, orientation);

        // From the red quarter into the green one.
        ImageExportService.Overwrite(path, [Crop(32, 0, 64, 16)]);

        AssertRedThenGreen(path, 16, 48);
    }

    [Theory]
    [InlineData(".png")]
    [InlineData(".tif")]
    [InlineData(".webp")]
    public void RemovingTags_LeavesThePhotoUpright(string extension)
    {
        using var temp = TestDirectory.Create();
        var path = TurnedPhotos.Write(temp.Path, "photo" + extension, 6);

        var result = MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps);

        Assert.True(result.RemovedCount > 0, result.ErrorMessage);
        TurnedPhotos.AssertFileIsUpright(path);
    }

    // V140-249: a JPEG keeps its picture data byte for byte, so it stays stored as it was and keeps
    // the tag that turns it.
    [Fact]
    public void RemovingTags_FromAJpeg_KeepsItsTurnTag()
    {
        using var temp = TestDirectory.Create();
        var path = TurnedPhotos.Write(temp.Path, "photo.jpg", 6);

        var result = MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps);

        Assert.True(result.RemovedCount > 0, result.ErrorMessage);
        using (var stored = new MagickImage(path))
            Assert.Equal((ushort)6, stored.GetExifProfile()?.GetValue(ExifTag.Orientation)?.Value);
        using var shown = MagickSafeReader.Read(path);
        TurnedPhotos.AssertUpright(shown);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void EditsFromOlderVersions_StillCutTheSamePart(int orientation)
    {
        using var temp = TestDirectory.Create();
        var path = TurnedPhotos.Write(temp.Path, "photo.jpg", orientation);
        var (x1, y1) = TurnedPhotos.ToStored(orientation, 32, 0);
        var (x2, y2) = TurnedPhotos.ToStored(orientation, 95, 15);
        WriteOldEdits(path, Crop(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x1 - x2) + 1, Math.Abs(y1 - y2) + 1));
        var service = new NonDestructiveEditService();

        var output = Path.Combine(temp.Path, "out.png");
        var result = service.Export(path, output);

        Assert.True(result.Success, result.Message);
        AssertRedThenGreen(output, 16, 48);

        // Saving the stack stores it converted, and it isn't converted a second time.
        Assert.True(service.AppendOperation(path, "resize", new Dictionary<string, string> { ["maxWidth"] = "32" }).Success);
        var saved = service.LoadSnapshot(path);
        Assert.Equal(2, saved.SchemaVersion);
        Assert.Equal(result.AppliedOperationCount + 1, saved.EnabledOperationCount);
        Assert.Equal(saved.Operations.Count, saved.Operations.Select(operation => operation.Id).Distinct().Count());
    }

    [Fact]
    public void EditsFromOlderVersions_KeepTheirOwnRotation()
    {
        using var temp = TestDirectory.Create();
        var path = TurnedPhotos.Write(temp.Path, "photo.jpg", 6);
        WriteOldEdits(path, Operation("rotate", ("degrees", "90")));

        var output = Path.Combine(temp.Path, "out.png");
        Assert.True(new NonDestructiveEditService().Export(path, output).Success);

        TurnedPhotos.AssertFileIsUpright(output);
    }

    [Theory]
    [InlineData("rotate", "2")]
    [InlineData("rotate", "360")]
    [InlineData("adjust", null)]
    public void EditsFromOlderVersions_WithoutATurnEndUpright(string kind, string? degrees)
    {
        using var temp = TestDirectory.Create();
        var path = TurnedPhotos.Write(temp.Path, "photo.jpg", 6);
        WriteOldEdits(path, degrees is null ? Operation(kind) : Operation(kind, ("degrees", degrees)));

        var output = Path.Combine(temp.Path, "out.png");
        Assert.True(new NonDestructiveEditService().Export(path, output).Success);

        using var image = new MagickImage(output);
        Assert.True(image.Width > image.Height);
    }

    [Fact]
    public void EditsFromOlderVersions_ThatAreSwitchedOffChangeNothing()
    {
        using var temp = TestDirectory.Create();
        var path = TurnedPhotos.Write(temp.Path, "photo.jpg", 6);
        WriteOldEdits(path, Crop(0, 0, 8, 8) with { Enabled = false });

        Assert.False(new NonDestructiveEditService().HasEnabledOperations(path));
    }

    [Fact]
    public void EditsFromOlderVersions_ArentTouchedWhileThePhotoCantBeRead()
    {
        using var temp = TestDirectory.Create();
        var path = TurnedPhotos.Write(temp.Path, "photo.jpg", 6);
        WriteOldEdits(path, Crop(0, 0, 8, 8));
        var before = File.ReadAllBytes(path + ".xmp");
        var service = new NonDestructiveEditService();

        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(1, service.LoadSnapshot(path).SchemaVersion);
            Assert.False(service.AppendOperation(path, "flip-horizontal").Success);
        }

        Assert.Equal(before, File.ReadAllBytes(path + ".xmp"));
        Assert.Equal(2, service.LoadSnapshot(path).SchemaVersion);
    }

    [Fact]
    public void TextRecognition_ReadsTheUprightPicture()
    {
        using var temp = TestDirectory.Create();
        var turned = TurnedPhotos.Write(temp.Path, "turned.jpg", 6);
        var plain = TurnedPhotos.Write(temp.Path, "plain.jpg", 1);

        using (var stream = OcrWorkflowController.OpenUpright(turned))
        using (var image = new MagickImage(stream))
        {
            TurnedPhotos.AssertUpright(image);
        }

        using var file = OcrWorkflowController.OpenUpright(plain);
        Assert.IsType<FileStream>(file);
    }

    [Theory]
    [InlineData(".jpg")]
    [InlineData(".webp")]
    public void SmartFilters_CallAPortraitPhotoPortrait(string extension)
    {
        using var temp = TestDirectory.Create();
        // Stored wide, so upright it's tall.
        var path = Path.Combine(temp.Path, "photo" + extension);
        using (var image = new MagickImage(MagickColors.Teal, 60, 40) { Orientation = Orientation.RightTop })
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            image.SetProfile(exif);
            image.Write(path);
        }

        var item = Assert.Single(AssetSmartFilterService.BuildIndex([path]));

        Assert.Equal((40, 60), (item.Width, item.Height));
        Assert.Equal("portrait", item.Orientation);
    }

    [Fact]
    public void WebPHeader_BringsItsTags()
    {
        using var temp = TestDirectory.Create();
        var path = TurnedPhotos.Write(temp.Path, "photo.webp", 6);

        using (var header = MagickSafeReader.Ping(path))
        {
            Assert.Equal(Orientation.RightTop, header.Orientation);
            Assert.Equal("A camera maker", header.GetExifProfile()?.GetValue(ExifTag.Make)?.Value);
        }

        // A length that runs past the end of the file is ignored.
        var bytes = File.ReadAllBytes(path);
        var length = bytes.AsSpan().IndexOf("EXIF"u8) + 4;
        bytes.AsSpan(length, 4).Fill(0xFF);
        using var damaged = MagickSafeReader.Ping(new MemoryStream(bytes), ".webp");
        Assert.Null(damaged.GetExifProfile());
    }

    [Fact]
    public void AnimatedWebP_HasTheSizeItIsShownIn()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "moving.webp");
        using (var frames = new MagickImageCollection())
        {
            for (var i = 0; i < 2; i++)
            {
                var frame = new MagickImage(i == 0 ? MagickColors.Red : MagickColors.Blue, 60, 40) { AnimationDelay = 10, Orientation = Orientation.RightTop };
                var exif = new ExifProfile();
                exif.SetValue(ExifTag.Orientation, (ushort)6);
                frame.SetProfile(exif);
                frames.Add(frame);
            }

            using var stream = File.Create(path);
            frames.Write(stream, MagickFormat.WebP);
        }

        Assert.True(File.ReadAllBytes(path).AsSpan().IndexOf("EXIF"u8) > 0);

        // Nothing turns the frames of an animation, so the header has to say the same.
        var loaded = ImageLoader.Load(path);
        Assert.Equal((loaded.PixelWidth, loaded.PixelHeight), ImageLoader.QuickDimensions(path));
    }

    private static void AssertRedThenGreen(string path, int red, int green)
    {
        using var image = new MagickImage(path);
        Assert.True(image.Orientation is Orientation.Undefined or Orientation.TopLeft);
        Assert.Equal(((uint)(red + green), 16u), (image.Width, image.Height));
        using var pixels = image.GetPixels();
        foreach (var x in new[] { 4, red - 5, red + 4, red + green - 5 })
        {
            var color = pixels.GetPixel(x, 8).ToColor()!.ToByteArray();
            TurnedPhotos.AssertColor(TurnedPhotos.ColorAt(32 + x, 8), (color[0], color[1], color[2]), $"column {x}");
        }
    }

    private static EditOperation Operation(string kind, params (string Key, string Value)[] parameters)
        => new(Guid.NewGuid().ToString("N"), kind, DateTimeOffset.UtcNow, true, parameters.ToDictionary(item => item.Key, item => item.Value));

    private static EditOperation Crop(int x, int y, int width, int height)
        => Operation("crop", ("x", $"{x}"), ("y", $"{y}"), ("width", $"{width}"), ("height", $"{height}"));

    private static void WriteOldEdits(string path, params EditOperation[] operations)
    {
        var stack = new { SchemaVersion = 1, SourceFileName = Path.GetFileName(path), UpdatedUtc = DateTimeOffset.UtcNow, Operations = operations };
        XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        new XDocument(
            new XElement(
                XName.Get("xmpmeta", "adobe:ns:meta/"),
                new XElement(
                    rdf + "RDF",
                    new XElement(rdf + "Description", new XElement(EditNamespace + "EditStack", JsonSerializer.Serialize(stack))))))
            .Save(path + ".xmp");
    }
}
