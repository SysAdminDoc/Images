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

        using var before = new MagickImage(photo);
        using var after = new MagickImage(path);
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
        CodecMetadata.Write(noise, written, noise.Write);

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
