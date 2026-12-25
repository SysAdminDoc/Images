using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class ExportEncoderIntegrationTests
{
    [Fact]
    public void Save_WithAStagedEncoder_WritesItsOutputAtTheRequestedPath()
    {
        using var temp = TestDirectory.Create();
        var encoder = ExportEncoderServiceTests.StagedEncoder(temp.Path, ExportEncoderKind.Oxipng);
        var encoded = ExportEncoderServiceTests.PngBytes(8, 6);
        var target = Path.Combine(temp.Path, "out", "copy.png");
        IReadOnlyList<string>? arguments = null;

        var saved = ImageExportService.Save(
            Bitmap(8, 6),
            target,
            92,
            0,
            0,
            new ExportEncoderSettings(PngOptimizationLevel: 5),
            inspectEncoder: kind =>
            {
                Assert.Equal(ExportEncoderKind.Oxipng, kind);
                return encoder;
            },
            encoderRunner: (_, args, _) =>
            {
                arguments = args;
                File.WriteAllBytes(args[4], encoded);
                return ExportEncoderServiceTests.Completed();
            });

        Assert.Equal(target, saved);
        Assert.Equal(encoded, File.ReadAllBytes(saved));
        Assert.NotNull(arguments);
        Assert.Equal(["-o", "5"], arguments!.Take(2));
        Assert.Equal(["copy.png"], Directory.GetFiles(Path.GetDirectoryName(target)!).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData(ExportEncoderHashState.NotStaged)]
    [InlineData(ExportEncoderHashState.Mismatch)]
    [InlineData(ExportEncoderHashState.Unreadable)]
    public void Save_WhenTheEncoderIsMissingOrNotThePinnedOne_UsesMagickAtTheSamePath(ExportEncoderHashState state)
    {
        using var temp = TestDirectory.Create();
        var pin = ExportEncoderRuntime.Pins.First(candidate => candidate.Kind == ExportEncoderKind.Cwebp);
        var status = new ExportEncoderStatus(
            pin,
            state == ExportEncoderHashState.NotStaged ? null : Path.Combine(temp.Path, "cwebp.exe"),
            state,
            state == ExportEncoderHashState.Mismatch ? new string('b', 64) : null,
            null);
        var target = Path.Combine(temp.Path, "copy.webp");

        var saved = ImageExportService.Save(
            Bitmap(8, 6),
            target,
            82,
            0,
            0,
            ExportEncoderSettings.Default,
            inspectEncoder: _ => status,
            encoderRunner: (_, _, _) => throw new InvalidOperationException("The encoder must not run."));

        Assert.Equal(target, saved);
        using var written = new MagickImage(saved);
        Assert.Equal(MagickFormat.WebP, written.Format);
        Assert.Equal(8u, written.Width);
    }

    [Fact]
    public void Save_WithoutEncoderSettings_NeverLooksForAnEncoder()
    {
        using var temp = TestDirectory.Create();
        var target = Path.Combine(temp.Path, "copy.avif");

        var saved = ImageExportService.Save(
            Bitmap(8, 6),
            target,
            72,
            0,
            0,
            encoderSettings: null,
            inspectEncoder: _ => throw new InvalidOperationException("No encoder lookup without settings."));

        Assert.Equal(target, saved);
        Assert.True(new FileInfo(saved).Length > 0);
    }

    [Fact]
    public void Save_WhenTheEncoderFails_LeavesTheDestinationUntouchedAndNoPartialFile()
    {
        using var temp = TestDirectory.Create();
        var encoder = ExportEncoderServiceTests.StagedEncoder(temp.Path, ExportEncoderKind.Cjxl);
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "exports")).FullName;
        var target = Path.Combine(folder, "copy.jxl");
        File.WriteAllText(target, "the previous export");
        string? partial = null;

        Assert.Throws<InvalidOperationException>(() => ImageExportService.Save(
            Bitmap(8, 6),
            target,
            90,
            0,
            0,
            ExportEncoderSettings.Default,
            inspectEncoder: _ => encoder,
            encoderRunner: (_, args, _) =>
            {
                partial = args[1];
                File.WriteAllBytes(partial, [0xFF, 0x0A, 0x00]);
                return new BoundedProcessResult(BoundedProcessStatus.Completed, 1, "", "JxlEncoderProcessOutput failed");
            }));

        Assert.Equal("the previous export", File.ReadAllText(target));
        Assert.Equal(["copy.jxl"], Directory.GetFiles(folder).Select(Path.GetFileName));
        Assert.NotNull(partial);
        Assert.False(File.Exists(partial));
    }

    [Fact]
    public void Save_WhenTheEncoderIsKilledAtTheTimeLimit_WritesNothing()
    {
        using var temp = TestDirectory.Create();
        var encoder = ExportEncoderServiceTests.StagedEncoder(temp.Path, ExportEncoderKind.Avifenc);
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "exports")).FullName;
        var target = Path.Combine(folder, "copy.avif");

        Assert.Throws<InvalidOperationException>(() => ImageExportService.Save(
            Bitmap(8, 6),
            target,
            72,
            0,
            0,
            ExportEncoderSettings.Default,
            inspectEncoder: _ => encoder,
            encoderRunner: (_, args, _) =>
            {
                File.WriteAllBytes(args[^3], [0, 0, 0, 0x1C]);
                return new BoundedProcessResult(BoundedProcessStatus.TimedOut, null, "", "");
            }));

        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    [Fact]
    public void BuildPreview_WithAStagedEncoder_EstimatesTheEncodersOutput()
    {
        using var temp = TestDirectory.Create();
        var encoder = ExportEncoderServiceTests.StagedEncoder(temp.Path, ExportEncoderKind.Oxipng);
        var encoded = ExportEncoderServiceTests.PngBytes(8, 6);
        var service = new ExportPreviewService(
            planC2paExport: (_, _) => C2paExportHandoff.Omitted(C2paExportReason.SourceHasNoManifest, "C2PA not written", ""),
            inspectEncoder: _ => encoder,
            encoderRunner: (_, args, _) =>
            {
                File.WriteAllBytes(args[4], encoded);
                return ExportEncoderServiceTests.Completed();
            });

        var result = service.BuildPreview(
            Bitmap(8, 6),
            sourcePath: null,
            new ExportPreviewRequest(".png", 92, Encoder: ExportEncoderSettings.Default));

        Assert.Equal(encoded.LongLength, result.Summary.EstimatedBytes);
    }

    [Fact]
    public void BuildPreview_WithoutAStagedEncoder_UsesMagickAsBefore()
    {
        var service = new ExportPreviewService(
            planC2paExport: (_, _) => C2paExportHandoff.Omitted(C2paExportReason.SourceHasNoManifest, "C2PA not written", ""),
            inspectEncoder: ExportEncoderServiceTests.MissingEncoder,
            encoderRunner: (_, _, _) => throw new InvalidOperationException("The encoder must not run."));

        var result = service.BuildPreview(
            Bitmap(8, 6),
            sourcePath: null,
            new ExportPreviewRequest(".webp", 82, Encoder: ExportEncoderSettings.Default));

        Assert.Equal("WEBP", result.Summary.FormatText);
        Assert.True(result.Summary.EstimatedBytes > 0);
    }

    [Theory]
    [InlineData(ExportEncoderKind.Oxipng, ".png")]
    [InlineData(ExportEncoderKind.Cwebp, ".webp")]
    [InlineData(ExportEncoderKind.Avifenc, ".avif")]
    [InlineData(ExportEncoderKind.Cjxl, ".jxl")]
    public void Save_WithTheStagedEncoderInLosslessMode_KeepsEveryPixel(ExportEncoderKind kind, string extension)
    {
        var status = ExportEncoderRuntime.Inspect(kind);
        Assert.SkipUnless(status.Available, $"{status.Pin.Name} isn't staged in this checkout.");
        using var temp = TestDirectory.Create();
        var source = Bitmap(37, 23);
        var settings = new ExportEncoderSettings(
            PngOptimizationLevel: 2,
            WebPLossless: true,
            AvifLossless: true,
            JxlLossless: true);
        var ran = false;

        var saved = ImageExportService.Save(
            source,
            Path.Combine(temp.Path, "copy" + extension),
            90,
            0,
            0,
            settings,
            inspectEncoder: _ => status,
            encoderRunner: (exe, arguments, timeout) =>
            {
                ran = true;
                return ExportEncoderService.RunProcess(exe, arguments, timeout);
            });

        Assert.True(ran);
        Assert.True(ExportEncoderService.HasSignature(kind, File.ReadAllBytes(saved)));
        using var expected = ImageExportService.CreateMagickImage(source);
        using var written = new MagickImage(saved);
        Assert.Equal(Rgb(expected), Rgb(written));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Encode_WithTheStagedCwebp_KeepsTheSourceColourProfileExifAndXmp(bool lossless)
    {
        var status = ExportEncoderRuntime.Inspect(ExportEncoderKind.Cwebp);
        Assert.SkipUnless(status.Available, "cwebp isn't staged in this checkout.");
        using var image = ExportEncoderServiceTests.SolidImage(16, 12);
        image.SetProfile(ColorProfiles.AdobeRGB1998);
        WebPMetadataTests.AddMetadata(image);
        image.Settings.SetDefine(MagickFormat.WebP, "lossless", lossless ? "true" : "false");
        using var byMagick = new MagickImage(image.ToByteArray(MagickFormat.WebP));

        var bytes = ExportEncoderService.Encode(image, status, new ExportEncoderSettings(WebPLossless: lossless), 82);

        using var written = new MagickImage(bytes);
        Assert.Equal(ColorProfiles.AdobeRGB1998.ToByteArray(), written.GetColorProfile()?.ToByteArray());
        Assert.Equal(byMagick.GetProfile("exif")!.ToByteArray(), written.GetProfile("exif")?.ToByteArray());
        Assert.Equal(byMagick.GetProfile("xmp")!.ToByteArray(), written.GetProfile("xmp")?.ToByteArray());
    }

    [Fact]
    public void SystemInfo_ForEachStagedEncoder_ShowsThePinnedVersion()
    {
        var staged = ExportEncoderRuntime.InspectAll(readVersions: true).Where(status => status.Available).ToList();
        Assert.SkipWhen(staged.Count == 0, "No export encoder is staged in this checkout.");

        foreach (var status in staged)
            Assert.Contains(status.Pin.Version, status.Version ?? "", StringComparison.Ordinal);
    }

    private static byte[] Rgb(IMagickImage<float> image)
    {
        using var pixels = image.GetPixels();
        return pixels.ToByteArray(PixelMapping.RGB) ?? [];
    }

    internal static BitmapSource Bitmap(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = (byte)(index * 7);
            pixels[index + 1] = (byte)(index * 3);
            pixels[index + 2] = (byte)(255 - index);
            pixels[index + 3] = 0xFF;
        }

        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }
}
