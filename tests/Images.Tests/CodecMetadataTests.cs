using System.Buffers.Binary;
using System.IO;
using System.Text;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class CodecMetadataTests
{
    [Fact]
    public void SavedPng_KeepsEveryProfile()
    {
        using var temp = TestDirectory.Create();
        var photo = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 64, 48);

        var path = ImageExportService.Save(photo, Path.Combine(temp.Path, "copy.png"), []);

        // The copy is upright, whatever way the camera was held.
        using var before = MagickSafeReader.Read(photo);
        using var after = new MagickImage(path);
        Assert.Equal((48u, 64u), (after.Width, after.Height));
        Assert.Equal(before.GetColorProfile()!.ToByteArray(), after.GetColorProfile()?.ToByteArray());
        Assert.NotNull(before.GetIptcProfile()?.GetValue(IptcTag.Caption)?.Value);
        Assert.Equal(before.GetIptcProfile()?.GetValue(IptcTag.Caption)?.Value, after.GetIptcProfile()?.GetValue(IptcTag.Caption)?.Value);
        Assert.Equal("A camera maker", after.GetExifProfile()?.GetValue(ExifTag.Make)?.Value);
        Assert.Contains("Rating", after.GetXmpProfile()?.ToXDocument()?.ToString());
        Assert.Equal(0, before.Compare(after, ErrorMetric.RootMeanSquared));
    }

    [Fact]
    public void SavedPng_StoresXmpWhereOtherProgramsLookForIt()
    {
        using var temp = TestDirectory.Create();
        var photo = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 64, 48);

        var png = File.ReadAllBytes(ImageExportService.Save(photo, Path.Combine(temp.Path, "copy.png"), []));

        // The first chunk behind the header, with its name after four bytes of length.
        Assert.True(png.AsSpan(33 + 4).StartsWith("iTXtXML:com.adobe.xmp\0\0\0\0\0<?xpacket"u8));
        Assert.Equal(-1, png.AsSpan().IndexOf("Raw profile type xmp"u8));
    }

    [Fact]
    public void Write_MovesAFileThatIsLongerThanItsBuffer()
    {
        using var noise = new MagickImage(MagickColors.Gray, 900, 700);
        noise.AddNoise(NoiseType.Random);
        noise.Format = MagickFormat.Png;
        using var plain = new MemoryStream();
        noise.Write(plain);
        Assert.InRange(plain.Length, (2 << 20) + 1, int.MaxValue);
        noise.SetProfile(new XmpProfile(JpegMetadataSamples.Xmp("xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmp:Rating=\"4\"")));

        using var written = new MemoryStream();
        CodecMetadata.Write([noise], written, noise.Write);

        written.Position = 0;
        using var after = new MagickImage(written);
        Assert.Equal(0, noise.Compare(after, ErrorMetric.RootMeanSquared), 3);
        Assert.NotNull(after.GetXmpProfile());
        Assert.NotNull(noise.GetXmpProfile());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PngFromAnotherProgram_KeepsItsRatingAndLosesItsLocation(bool packed, bool behindPixels)
    {
        using var temp = TestDirectory.Create();
        var path = MultiFrameSamples.WritePngWithXmp(temp.Path, "photo.png", packed, behindPixels);
        var cleaned = Path.Combine(temp.Path, "cleaned.png");
        File.Copy(path, cleaned);

        ImageExportService.Overwrite(path, [Flip()]);
        Assert.Equal(2, MetadataEditService.StripMetadata(cleaned, MetadataStripCategory.Gps).RemovedCount);

        Assert.True(MultiFrameSamples.HasLocation(path));
        Assert.True(MultiFrameSamples.HasRating(path));
        Assert.False(MultiFrameSamples.HasLocation(cleaned));
        Assert.True(MultiFrameSamples.HasRating(cleaned));
    }

    [Theory]
    [InlineData("photo.png", ".png")]
    [InlineData("photo.gif", ".gif")]
    [InlineData("photo.gif", ".png")]
    public async Task Batch_RemovesALocationTheCodecCannotSee(string name, string extension)
    {
        using var temp = TestDirectory.Create();
        var source = WriteHiddenLocation(temp.Path, name);
        var preset = new BatchProcessorPreset("Clean", extension, 92, 0, 0,
        [
            new BatchOperationStep(BatchOperationKinds.StripMetadata, new Dictionary<string, string> { ["categories"] = "gps" }),
            new BatchOperationStep(BatchOperationKinds.ExportCopy, new Dictionary<string, string> { ["extension"] = extension, ["quality"] = "92" })
        ]);

        var result = await new BatchProcessorService().RunAsync([source], preset, Path.Combine(temp.Path, "out"), dryRun: false, maxConcurrency: 1);

        var item = Assert.Single(result.Items);
        Assert.True(item.Success, item.Error);
        Assert.False(MultiFrameSamples.HasLocation(item.FinalPath));
        Assert.True(MultiFrameSamples.HasRating(item.FinalPath));
    }

    [Theory]
    [InlineData("photo.png", ".png")]
    [InlineData("photo.gif", ".png")]
    [InlineData("photo.png", ".gif")]
    public void MacroCopy_KeepsTheRating(string name, string extension)
    {
        using var temp = TestDirectory.Create();
        var source = WriteHiddenLocation(temp.Path, name);
        var plan = new MacroActionPlan("Copy",
            [new MacroActionStep("export-copy", new Dictionary<string, string> { ["extension"] = extension })]);

        var result = new MacroActionService().Run(plan, [source], new MacroRunOptions(Path.Combine(temp.Path, "out"), DryRun: false));

        var item = Assert.Single(result.Items);
        Assert.True(item.Success, item.Error);
        Assert.True(MultiFrameSamples.HasRating(item.FinalPath));
    }

    [Fact]
    public void SavedPng_HoldsItsLocationOnlyWhereItCanBeRemoved()
    {
        using var temp = TestDirectory.Create();
        var photo = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 64, 48);
        var path = ImageExportService.Save(photo, Path.Combine(temp.Path, "copy.png"), []);
        Assert.True(Holds(path, "eXIf"));

        Assert.False(Holds(path, "exif:GPS"));
        Assert.False(Holds(path, "exif:Make"));
        Assert.Equal(2, MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps).RemovedCount);

        Assert.False(Holds(path, "GPS"));
        using var after = new MagickImage(path);
        Assert.Equal("A camera maker", after.GetExifProfile()?.GetValue(ExifTag.Make)?.Value);
        Assert.DoesNotContain(after.GetExifProfile()!.Values, value => value.Tag == ExifTag.GPSLatitude);
    }

    [Theory]
    [InlineData("exif:GPSLatitude", 1)]
    [InlineData("photoshop:City", 1)]
    [InlineData("exif:GPSInfo", 0)]
    [InlineData("exif:Make", 0)]
    public void PngWithTagsStoredAsText_LosesItsLocation(string keyword, int expected)
    {
        using var temp = TestDirectory.Create();
        using var image = new MagickImage(MagickColors.Teal, 6, 4);
        var png = image.ToByteArray(MagickFormat.Png);
        byte[] content = [.. "tEXt"u8, .. Encoding.ASCII.GetBytes(keyword), 0, .. "27/1, 20/1"u8];
        var length = new byte[4];
        var checksum = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, content.Length - 4);
        BinaryPrimitives.WriteUInt32BigEndian(checksum, Crc32Checksum.Compute(content));
        var path = Path.Combine(temp.Path, "photo.png");
        File.WriteAllBytes(path, [.. png[..33], .. length, .. content, .. checksum, .. png[33..]]);

        Assert.Equal(expected, MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps).RemovedCount);

        Assert.Equal(expected == 0, Holds(path, keyword));
    }

    [Fact]
    public void Jpeg2000_KeepsItsTagsAndLosesItsLocation()
    {
        using var temp = TestDirectory.Create();
        var photo = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 64, 48);
        var path = ImageExportService.Save(photo, Path.Combine(temp.Path, "photo.jp2"), []);
        Assert.True(Holds(path, "JpgTiffExif->JP2II*"));

        ImageExportService.Overwrite(path, [Flip()]);

        Assert.True(Holds(path, "Rating=\"4\""));
        Assert.True(Holds(path, "A caption"));
        using (var edited = MagickSafeReader.Read(path))
        {
            CodecMetadata.Restore(path, [edited]);
            Assert.Equal("A camera maker", edited.GetExifProfile()?.GetValue(ExifTag.Make)?.Value);
            Assert.NotNull(edited.GetExifProfile()?.GetValue(ExifTag.GPSLatitude));
        }

        Assert.Equal(2, MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps).RemovedCount);
        using var cleaned = MagickSafeReader.Read(path);
        CodecMetadata.Restore(path, [cleaned]);
        Assert.Equal("A camera maker", cleaned.GetExifProfile()?.GetValue(ExifTag.Make)?.Value);
        Assert.Null(cleaned.GetExifProfile()?.GetValue(ExifTag.GPSLatitude));
        Assert.Equal(1, Count(File.ReadAllBytes(path), "JpgTiffExif->JP2"));
    }

    [Fact]
    public void TagsTooLongForAJpeg_LeaveRoomForTheRest()
    {
        using var temp = TestDirectory.Create();
        var source = Path.Combine(temp.Path, "photo.png");
        using (var image = new MagickImage(MagickColors.Teal, 16, 16) { Format = MagickFormat.Png })
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Make, "A camera maker");
            exif.SetValue(ExifTag.MakerNote, new byte[80_000]);
            image.SetProfile(exif);
            image.SetProfile(new ImageProfile("xmp", JpegMetadataSamples.Xmp(
                "xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmp:Rating=\"4\"",
                $"<dc:source>{new string('x', 80_000)}</dc:source>")));
            using var stream = new FileStream(source, FileMode.Create, FileAccess.ReadWrite);
            CodecMetadata.Write([image], stream, image.Write);
        }

        var path = ImageExportService.Save(source, Path.Combine(temp.Path, "copy.jpg"), []);

        using var copy = new MagickImage(path);
        Assert.Equal("A camera maker", copy.GetExifProfile()?.GetValue(ExifTag.Make)?.Value);
        Assert.True(Holds(path, "Rating=\"4\""));
    }

    [Fact]
    public void Gif_KeepsTheTimingOfFramesWithoutAControlBlock()
    {
        using var temp = TestDirectory.Create();
        var path = MultiFrameSamples.Write(temp.Path, "a.gif");
        var gif = File.ReadAllBytes(path);
        ReadOnlySpan<byte> controlBlock = [0x21, 0xF9, 0x04];
        var third = 0;
        for (var i = 0; i < 3; i++)
            third += gif.AsSpan(third).IndexOf(controlBlock) + (i < 2 ? 1 : 0);
        File.WriteAllBytes(path, [.. gif[..third], .. gif[(third + 8)..]]);

        using (var frames = InPlaceImageFile.ReadFrames(path, FrameLayout.Animation))
            Assert.Equal([7u, 10u, 0u, 16u, 19u], frames.Select(frame => frame.AnimationDelay));
        ImageExportService.Overwrite(path, [Flip()]);

        Assert.Equal("70,100,0,160,190", MultiFrameSamples.ReadTimeline(path).Delays);
    }

    [Fact]
    public void EditedGif_StartsWithAFullFrame()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "sticker.gif");
        using (var frames = new MagickImageCollection())
        {
            // The clear margin is what programs paint in a solid color when it's trimmed off.
            for (var i = 0; i < 3; i++)
            {
                var frame = new MagickImage(MagickColors.Transparent, 60, 40) { AnimationDelay = 10, GifDisposeMethod = GifDisposeMethod.Background };
                using var mark = new MagickImage(MagickColors.Red, 12, 10);
                frame.Composite(mark, 10 + i * 9, 12, CompositeOperator.Over);
                frames.Add(frame);
            }

            using var stream = File.Create(path);
            frames.Write(stream, MagickFormat.Gif);
        }

        using var expected = MultiFrameSamples.ReadPictures(path);
        ImageExportService.Overwrite(path, [Flip()]);

        using (var stored = new MagickImageCollection(path))
        {
            Assert.Equal((60u, 40u), (stored[0].Width, stored[0].Height));
            Assert.True(stored[1].Width < 60);
        }

        foreach (var frame in expected)
            frame.Flop();
        using var after = MultiFrameSamples.ReadPictures(path);
        MultiFrameSamples.AssertSamePictures(expected, after);
    }

    private static bool Holds(string path, string text) => Count(File.ReadAllBytes(path), text) > 0;

    private static int Count(byte[] data, string text) => data.AsSpan().Count(Encoding.ASCII.GetBytes(text));

    private static string WriteHiddenLocation(string folder, string name)
    {
        if (name.EndsWith(".png", StringComparison.Ordinal))
            return MultiFrameSamples.WritePngWithXmp(folder, name, packed: true, behindPixels: true);

        var path = Path.Combine(folder, name);
        using (var image = new MagickImage(MagickColors.Teal, 60, 40))
            image.Write(path);
        MultiFrameSamples.AddGifXmp(path);
        return path;
    }

    private static EditOperation Flip()
        => new("flip", "flip-horizontal", DateTimeOffset.UtcNow, true, new Dictionary<string, string>());
}
