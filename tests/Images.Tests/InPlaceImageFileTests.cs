using System.IO;
using System.Text;
using ImageMagick;
using ImageMagick.Formats;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

public sealed class InPlaceImageFileTests
{
    [Theory]
    [InlineData("a.gif", FrameLayout.Animation)]
    [InlineData("a.webp", FrameLayout.Animation)]
    [InlineData("a.tif", FrameLayout.Pages)]
    public void Inspect_TellsAnimationsAndPagesApart(string name, FrameLayout expected)
    {
        using var temp = TestDirectory.Create();

        Assert.Equal(expected, InPlaceImageFile.Inspect(MultiFrameSamples.Write(temp.Path, name)));
    }

    [Theory]
    [InlineData("photo.jpg")]
    [InlineData("photo.png")]
    [InlineData("photo.gif")]
    [InlineData("photo.webp")]
    [InlineData("photo.tif")]
    [InlineData("photo.bmp")]
    [InlineData("photo.tga")]
    [InlineData("photo.avif")]
    [InlineData("photo.jxl")]
    public void Inspect_ReportsOneFlatPictureAsSingle(string name)
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, name);
        using (var image = new MagickImage(MagickColors.Teal, 16, 12))
            image.Write(path);

        Assert.Equal(FrameLayout.Single, InPlaceImageFile.Inspect(path));
    }

    [Fact]
    public void Inspect_ReportsWhatARewriteWouldLoseAsOther()
    {
        using var temp = TestDirectory.Create();
        var avif = Path.Combine(temp.Path, "moving.avif");
        File.WriteAllBytes(avif, [0, 0, 0, 24, .. "ftypavif"u8, 0, 0, 0, 0, .. "avifavis"u8, .. new byte[40]]);
        var moreFramesThanTheDecoderLists = Path.Combine(temp.Path, "long.gif");
        using (var frames = new MagickImageCollection())
        {
            for (var i = 0; i < 2; i++)
                frames.Add(new MagickImage(i % 2 == 0 ? MagickColors.Red : MagickColors.Blue, 2, 2));
            using var stream = File.Create(moreFramesThanTheDecoderLists);
            frames.Write(stream, MagickFormat.Gif);
        }

        RepeatFrames(moreFramesThanTheDecoderLists, times: MagickSecurityPolicy.ListLengthLimit / 2);

        Assert.Equal(FrameLayout.Other, InPlaceImageFile.Inspect(MultiFrameSamples.WriteAnimatedPng(temp.Path, "moving.png")));
        Assert.Equal(FrameLayout.Other, InPlaceImageFile.Inspect(MultiFrameSamples.WriteLayeredTiff(temp.Path, "layers.tif")));
        Assert.Equal(FrameLayout.Other, InPlaceImageFile.Inspect(avif));
        Assert.Equal(FrameLayout.Other, InPlaceImageFile.Inspect(WriteSeveralStills(temp.Path)));
        Assert.Equal(FrameLayout.Other, InPlaceImageFile.Inspect(WriteJp2(temp.Path, "unknown.jp2", "asoc")));
        Assert.Equal(FrameLayout.Other, InPlaceImageFile.Inspect(WriteJp2(temp.Path, "private.jp2", "uuid")));
        Assert.Equal(FrameLayout.Single, InPlaceImageFile.Inspect(WriteJp2(temp.Path, "plain.jp2", "free")));
        Assert.Equal(FrameLayout.Other, InPlaceImageFile.Inspect(moreFramesThanTheDecoderLists));
        Assert.Equal(FrameLayout.Other, InPlaceImageFile.Inspect(temp.WriteFile("document.jpg", "%PDF-1.7")));
        Assert.Equal(FrameLayout.Other, InPlaceImageFile.Inspect(temp.WriteFile("broken.gif", "GIF89a")));
    }

    [Theory]
    [InlineData("a.gif")]
    [InlineData("a.webp")]
    [InlineData("a.tif")]
    public void StripMetadata_KeepsEveryFrame(string name)
    {
        using var temp = TestDirectory.Create();
        var path = MultiFrameSamples.Write(temp.Path, name);
        var timeline = MultiFrameSamples.ReadTimeline(path);
        using var pictures = MultiFrameSamples.ReadPictures(path);
        Assert.True(MultiFrameSamples.HasLocation(path));

        var preview = MetadataEditService.PreviewStrip(path, MetadataStripCategory.Gps);
        var result = MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps);

        Assert.Equal(["Xmp:GPSLatitude", "Xmp:GPSLongitude"], result.RemovedTagNames);
        Assert.Equal(result.RemovedTagNames, preview.RemovedTagNames);
        Assert.Equal(timeline, MultiFrameSamples.ReadTimeline(path));
        // The WebP encoder itself joins the two frames that look the same into one longer frame.
        Assert.Equal(name == "a.gif" ? 5 : 4, timeline.Count);
        Assert.False(MultiFrameSamples.HasLocation(path));
        Assert.True(MultiFrameSamples.HasRating(path));
        using var after = MultiFrameSamples.ReadPictures(path);
        MultiFrameSamples.AssertSamePictures(pictures, after);
    }

    [Theory]
    [InlineData("a.gif")]
    [InlineData("a.webp")]
    [InlineData("a.tif")]
    public void Overwrite_RotatesEveryFrame(string name)
    {
        using var temp = TestDirectory.Create();
        var path = MultiFrameSamples.Write(temp.Path, name);
        var timeline = MultiFrameSamples.ReadTimeline(path);
        using var expected = MultiFrameSamples.ReadPictures(path);
        foreach (var picture in expected)
        {
            picture.Rotate(90);
            picture.ResetPage();
        }

        ImageExportService.Overwrite(path, [Rotate(90)]);

        Assert.Equal(timeline, MultiFrameSamples.ReadTimeline(path));
        using var after = MultiFrameSamples.ReadPictures(path);
        MultiFrameSamples.AssertSamePictures(expected, after);
        Assert.True(MultiFrameSamples.HasRating(path));
        AssertOneReadableXmpBlock(path);
    }

    [Fact]
    public void AnimatedWebP_KeepsItsColorProfileAndExif()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "a.webp");
        var colors = ColorProfiles.AdobeRGB1998.ToByteArray();
        using (var frames = new MagickImageCollection())
        {
            for (var i = 0; i < 2; i++)
            {
                var frame = new MagickImage(i == 0 ? MagickColors.Red : MagickColors.Blue, 20, 10) { AnimationDelay = 10 };
                var exif = new ExifProfile();
                exif.SetValue(ExifTag.Model, "Camera 7");
                exif.SetValue(ExifTag.GPSDateStamp, "2026:01:02");
                frame.SetProfile(exif);
                frame.SetProfile(new ImageProfile("icc", colors));
                frames.Add(frame);
            }

            using var stream = File.Create(path);
            frames.Write(stream, new WebPWriteDefines { Lossless = true });
        }

        Assert.Equal(1, MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps).RemovedCount);
        ImageExportService.Overwrite(path, [Rotate(90)]);

        using var after = InPlaceImageFile.ReadFrames(path, FrameLayout.Animation);
        Assert.Equal(2, after.Count);
        Assert.Equal(colors, after[0].GetProfile("icc")?.ToByteArray());
        Assert.Equal("Camera 7", after[0].GetExifProfile()?.GetValue(ExifTag.Model)?.Value);
        Assert.Null(after[0].GetExifProfile()?.GetValue(ExifTag.GPSDateStamp));
    }

    [Fact]
    public void StillGif_KeepsItsRatingAndLosesItsLocation()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "photo.gif");
        using (var image = new MagickImage(MagickColors.Teal, 60, 40))
            image.Write(path);
        MultiFrameSamples.AddGifXmp(path);

        ImageExportService.Overwrite(path, [Rotate(90)]);
        Assert.True(MultiFrameSamples.HasLocation(path));
        Assert.Equal(2, MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps).RemovedCount);

        Assert.False(MultiFrameSamples.HasLocation(path));
        Assert.True(MultiFrameSamples.HasRating(path));
        AssertOneReadableXmpBlock(path);
        Assert.Equal(1, MetadataEditService.StripMetadata(path, MetadataStripCategory.All).RemovedCount);
        Assert.False(MultiFrameSamples.HasRating(path));
    }

    [Theory]
    [InlineData("a.gif")]
    [InlineData("a.webp")]
    public void Overwrite_CropsEveryAnimationFrame(string name)
    {
        using var temp = TestDirectory.Create();
        var path = MultiFrameSamples.Write(temp.Path, name);
        var timeline = MultiFrameSamples.ReadTimeline(path);
        using var expected = MultiFrameSamples.ReadPictures(path);
        foreach (var picture in expected)
        {
            picture.Crop(new MagickGeometry(5, 4, 40, 20));
            picture.ResetPage();
        }

        ImageExportService.Overwrite(path, [Crop(5, 4, 40, 20)]);

        Assert.Equal(timeline, MultiFrameSamples.ReadTimeline(path));
        using var after = MultiFrameSamples.ReadPictures(path);
        MultiFrameSamples.AssertSamePictures(expected, after);
    }

    [Fact]
    public void Overwrite_KeepsClearAreasOfAnAnimationClear()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "sticker.gif");
        using (var frames = new MagickImageCollection())
        {
            for (var i = 0; i < 3; i++)
            {
                frames.Add(new MagickImage(i == 1 ? MagickColors.Green : MagickColors.Red, 20, 20)
                {
                    Page = new MagickGeometry(10 + i * 8, 5, 60, 40),
                    AnimationDelay = 10,
                    GifDisposeMethod = GifDisposeMethod.Background
                });
            }

            using var stream = File.Create(path);
            frames.Write(stream, MagickFormat.Gif);
        }

        using var expected = MultiFrameSamples.ReadPictures(path);
        Assert.Equal(0, Alpha(expected[0], 1, 1));
        var shown = Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(ImageLoader.Load(path).Image);
        var corner = new byte[4];
        shown.CopyPixels(new System.Windows.Int32Rect(1, 1, 1, 1), corner, 4, 0);
        Assert.Equal(0, corner[3]);

        ImageExportService.Overwrite(path, [Rotate(180)]);

        foreach (var picture in expected)
            picture.Rotate(180);
        using var after = MultiFrameSamples.ReadPictures(path);
        MultiFrameSamples.AssertSamePictures(expected, after);
        Assert.Equal(0, Alpha(after[0], 1, 1));
    }

    [Fact]
    public void Overwrite_RefusesToCropAMultiPageTiff()
    {
        using var temp = TestDirectory.Create();
        var path = MultiFrameSamples.Write(temp.Path, "scan.tif");
        var before = File.ReadAllBytes(path);

        var refused = Assert.Throws<InPlaceEditRefusedException>(() => ImageExportService.Overwrite(path, [Crop(0, 0, 10, 10)]));

        Assert.Equal(Strings.InPlaceEditPages, refused.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void EditsThatWouldLoseFrames_AreRefusedAndLeaveTheFileAlone()
    {
        using var temp = TestDirectory.Create();
        var path = MultiFrameSamples.WriteAnimatedPng(temp.Path, "moving.png");
        var before = File.ReadAllBytes(path);
        using var repaired = new MagickImage(MagickColors.Red, 60, 40);

        Assert.Equal(
            Strings.InPlaceEditFrames,
            Assert.Throws<InPlaceEditRefusedException>(() => ImageExportService.Overwrite(path, [Rotate(90)])).Message);
        Assert.Throws<InPlaceEditRefusedException>(() => ImageExportService.Overwrite(path, repaired));
        Assert.Throws<InPlaceEditRefusedException>(() => MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps));
        // No camera data in there, and saying so doesn't need a rewrite.
        Assert.Equal(0, MetadataEditService.StripMetadata(path, MetadataStripCategory.DeviceInfo).RemovedCount);
        Assert.Equal(before, File.ReadAllBytes(path));

        var gif = MultiFrameSamples.Write(temp.Path, "a.gif");
        Assert.Throws<InPlaceEditRefusedException>(() => ImageExportService.Overwrite(gif, repaired));
    }

    [Theory]
    [InlineData(CompressionMethod.LZW)]
    [InlineData(CompressionMethod.Group4)]
    [InlineData(CompressionMethod.Zip)]
    public void TiffCompression_SurvivesAnEditInPlace(CompressionMethod compression)
    {
        using var temp = TestDirectory.Create();
        var pages = MultiFrameSamples.Write(temp.Path, "scan.tif", compression);
        var single = Path.Combine(temp.Path, "page.tif");
        using (var page = MagickSafeReader.Read(pages))
        {
            page.Settings.Compression = compression;
            page.Write(single);
        }

        foreach (var path in new[] { pages, single })
        {
            MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps);
            ImageExportService.Overwrite(path, [Rotate(90)]);

            using var after = MagickSafeReader.ReadCollection(path);
            Assert.All(after, page => Assert.Equal(compression, page.Compression));
        }
    }

    [Fact]
    public void TiffPagesWithDifferentCompression_KeepTheirPixels()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "mixed.tif");
        using var gradient = new MagickImage(MagickColors.White, 64, 40);
        for (var i = 0; i < 16; i++)
        {
            using var step = new MagickImage(new MagickColor((ushort)(i * 4000), (ushort)(i * 4000), (ushort)(i * 4000)), 4, 40);
            gradient.Composite(step, i * 4, 0, CompositeOperator.Over);
        }

        WriteTiffPages(
            path,
            (MultiFrameSamples.Write(temp.Path, "bw.tif", CompressionMethod.Group4), CompressionMethod.Group4),
            (WriteTiff(temp.Path, "gray.tif", gradient), CompressionMethod.LZW));

        ImageExportService.Overwrite(path, [Rotate(180)]);

        gradient.Rotate(180);
        using var after = MagickSafeReader.ReadCollection(path);
        Assert.Equal(2, after.Count);
        Assert.Equal(0, gradient.Compare(after[1], ErrorMetric.RootMeanSquared), 3);
    }

    [Fact]
    public void BlackAndWhiteTiff_KeepsColorsAddedByAnEdit()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "scan.tif");
        using (var page = new MagickImage(MagickColors.White, 60, 40) { ColorType = ColorType.Bilevel })
        {
            page.Settings.Compression = CompressionMethod.Group4;
            page.Write(path);
        }

        ImageExportService.Overwrite(path, [Operation("effects", ("vignette", "60")), Rotate(90)]);

        using var after = MagickSafeReader.Read(path);
        Assert.True(after.TotalColors > 2, $"{after.TotalColors} colors");
    }

    [Fact]
    public void LosslessWebP_StaysLossless()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "drawing.webp");
        using var picture = Noise();
        picture.Write(path, new WebPWriteDefines { Lossless = true });

        ImageExportService.Overwrite(path, [Rotate(90)]);

        picture.Rotate(90);
        using var after = MagickSafeReader.Read(path);
        Assert.Equal(0, picture.Compare(after, ErrorMetric.RootMeanSquared), 5);
    }

    [Theory]
    [InlineData(".gif")]
    [InlineData(".png")]
    [InlineData(".tif")]
    public void Crop_LeavesNoOldCanvasBehind(string extension)
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "photo" + extension);
        using (var image = new MagickImage(MagickColors.Teal, 60, 40))
            image.Write(path);

        ImageExportService.Overwrite(path, [Crop(10, 8, 30, 20)]);

        using var after = MagickSafeReader.Read(path);
        Assert.Equal((30u, 20u), (after.Width, after.Height));
        Assert.Equal((0, 0), (after.Page.X, after.Page.Y));
        Assert.True(after.Page.Width is 0 or 30, after.Page.ToString());
    }

    [Theory]
    [InlineData("100%d")]
    [InlineData("shots %03d")]
    public void Writes_WorkInAFolderWithAPercentSign(string folderName)
    {
        using var temp = TestDirectory.Create();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, folderName)).FullName;
        var path = MultiFrameSamples.Write(folder, "a%d.gif");

        MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps);
        ImageExportService.Overwrite(path, [Rotate(90)]);
        var copy = ImageExportService.Save(path, Path.Combine(folder, "copy%d.png"), []);

        Assert.False(MultiFrameSamples.HasLocation(path));
        Assert.Equal(
            [path, copy],
            Directory.GetFiles(folder).OrderBy(file => file, StringComparer.Ordinal));
        Assert.Equal([folder], Directory.GetDirectories(temp.Path));
    }

    [Fact]
    public void SaveCopy_WritesThePageOnScreen()
    {
        using var temp = TestDirectory.Create();
        var path = MultiFrameSamples.Write(temp.Path, "scan.tif");
        using var pages = MagickSafeReader.ReadCollection(path);
        var onScreen = Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(ImageLoader.Load(path, pageIndex: 2).Image);

        var plain = ImageExportService.SaveCopyWithC2paHandoff(path, onScreen, Path.Combine(temp.Path, "plain.png"), pageIndex: 2);
        var edited = new NonDestructiveEditService().Export(path, Path.Combine(temp.Path, "edited.png"), pageIndex: 2);

        Assert.True(edited.Success, edited.Message);
        foreach (var copy in new[] { plain.OutputPath, edited.OutputPath })
        {
            using var saved = MagickSafeReader.Read(copy);
            Assert.Equal(0, pages[2].Compare(saved, ErrorMetric.RootMeanSquared), 3);
            Assert.NotEqual(0, pages[0].Compare(saved, ErrorMetric.RootMeanSquared), 3);
        }
    }

    [Fact]
    public void StripMetadata_LooksInsideDocumentsWithoutRenderingThem()
    {
        using var temp = TestDirectory.Create();
        // Neither one is a real document, so rendering would fail.
        var plain = temp.WriteFile("plain.pdf", "%PDF-1.7 nothing here");
        var located = temp.WriteFile(
            "located.pdf",
            "%PDF-1.7 " + new string('x', 64 * 1024 - 14) + "exif:GPSLatitude=\"27,20.5N\"");

        Assert.Equal(0, MetadataEditService.StripMetadata(plain, MetadataStripCategory.Gps).RemovedCount);
        Assert.Equal(
            Strings.InPlaceEditFormat,
            Assert.Throws<InPlaceEditRefusedException>(() => MetadataEditService.StripMetadata(located, MetadataStripCategory.Gps)).Message);
        Assert.True(MetadataEditService.PreviewStrip(temp.WriteFile("book.cbz", "PK"), MetadataStripCategory.Gps).ReadFailed);
    }

    private static string WriteSeveralStills(string folder)
    {
        var path = Path.Combine(folder, "stills.avif");
        using var stills = new MagickImageCollection { new MagickImage(MagickColors.Red, 64, 64), new MagickImage(MagickColors.Blue, 64, 64) };
        using var stream = File.Create(path);
        stills.Write(stream, MagickFormat.Avif);
        return path;
    }

    private static string WriteJp2(string folder, string name, string extraBox)
    {
        var path = Path.Combine(folder, name);
        using var image = new MagickImage(MagickColors.Red, 16, 16);
        File.WriteAllBytes(path, [.. image.ToByteArray(MagickFormat.Jp2), 0, 0, 0, 28, .. Encoding.ASCII.GetBytes(extraBox), .. new byte[20]]);
        return path;
    }

    private static void AssertOneReadableXmpBlock(string path)
    {
        var text = Encoding.UTF8.GetString(File.ReadAllBytes(path));
        var start = text.IndexOf("<x:xmpmeta", StringComparison.Ordinal);
        var end = text.IndexOf("</x:xmpmeta>", StringComparison.Ordinal) + "</x:xmpmeta>".Length;
        System.Xml.Linq.XDocument.Parse(text[start..end]);
        if (path.EndsWith(".gif", StringComparison.Ordinal))
        {
            Assert.Equal(2, text.Split("XMP DataXMP").Length);
            Assert.Equal(0x3B, File.ReadAllBytes(path)[^1]);
        }
    }

    private static EditOperation Rotate(int degrees) => Operation("rotate", ("degrees", degrees.ToString()));

    private static EditOperation Crop(int x, int y, int width, int height)
        => Operation("crop", ("x", $"{x}"), ("y", $"{y}"), ("width", $"{width}"), ("height", $"{height}"));

    private static EditOperation Operation(string kind, params (string Key, string Value)[] parameters)
        => new(kind, kind, DateTimeOffset.UtcNow, true, parameters.ToDictionary(item => item.Key, item => item.Value), kind);

    private static double Alpha(IMagickImage<float> picture, int x, int y)
    {
        using var pixels = picture.GetPixels();
        return pixels.GetPixel(x, y).ToColor()!.A;
    }

    private static MagickImage Noise()
    {
        var bytes = new byte[40 * 30 * 3];
        new Random(5).NextBytes(bytes);
        return new MagickImage(bytes, new PixelReadSettings(40, 30, StorageType.Char, PixelMapping.RGB));
    }

    private static string WriteTiff(string folder, string name, MagickImage page)
    {
        var path = Path.Combine(folder, name);
        page.Settings.Compression = CompressionMethod.LZW;
        page.Write(path);
        return path;
    }

    // The codec uses one compression per file, so join two files by pointing the first page's
    // "next page" link at the second, with every offset in the second moved along.
    private static void WriteTiffPages(string path, params (string Source, CompressionMethod Expected)[] parts)
    {
        var first = FirstPageOnly(File.ReadAllBytes(parts[0].Source));
        if (first.Length % 2 == 1)
            first = [.. first, 0];
        var second = File.ReadAllBytes(parts[1].Source);
        var shift = (uint)first.Length;
        var secondStart = BitConverter.ToUInt32(second, 4);
        MoveOffsets(second, secondStart, shift);
        BitConverter.GetBytes(secondStart + shift).CopyTo(first, NextPageLink(first));
        File.WriteAllBytes(path, [.. first, .. second]);

        using var written = MagickSafeReader.ReadCollection(path);
        Assert.Equal(parts.Select(part => part.Expected), written.Select(page => page.Compression));
    }

    private static byte[] FirstPageOnly(byte[] tiff)
    {
        BitConverter.GetBytes(0u).CopyTo(tiff, NextPageLink(tiff));
        return tiff;
    }

    private static int NextPageLink(byte[] tiff)
    {
        var start = (int)BitConverter.ToUInt32(tiff, 4);
        return start + 2 + BitConverter.ToUInt16(tiff, start) * 12;
    }

    private static void MoveOffsets(byte[] tiff, uint start, uint shift)
    {
        int[] sizes = [0, 1, 1, 2, 4, 8, 1, 1, 2, 4, 8, 4, 8];
        var count = BitConverter.ToUInt16(tiff, (int)start);
        for (var i = 0; i < count; i++)
        {
            var entry = (int)start + 2 + i * 12;
            var tag = BitConverter.ToUInt16(tiff, entry);
            var length = sizes[BitConverter.ToUInt16(tiff, entry + 2)] * BitConverter.ToUInt32(tiff, entry + 4);
            var value = BitConverter.ToUInt32(tiff, entry + 8);
            if (length > 4)
            {
                if (tag == 273) // a list of strip positions, which are offsets themselves
                {
                    for (var at = (int)value; at < value + length; at += 4)
                        BitConverter.GetBytes(BitConverter.ToUInt32(tiff, at) + shift).CopyTo(tiff, at);
                }

                BitConverter.GetBytes(value + shift).CopyTo(tiff, entry + 8);
            }
            else if (tag == 273)
            {
                BitConverter.GetBytes(value + shift).CopyTo(tiff, entry + 8);
            }
        }
    }

    // Repeats the picture data of a GIF until it holds more frames than the decoder lists.
    private static void RepeatFrames(string path, int times)
    {
        var gif = File.ReadAllBytes(path);
        var firstFrame = gif.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x21, 0xF9, 0x04]);
        var frames = gif[firstFrame..^1];
        File.WriteAllBytes(path, [.. gif[..^1], .. Enumerable.Repeat(frames, times).SelectMany(block => block), .. gif[^1..]]);
    }
}
