using System.IO;
using ImageMagick;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

public sealed class LosslessRepackServiceTests
{
    [Fact]
    public void Repack_ReplacesAFileWithASmallerCopyOfTheSamePixels_AndOneUndoPutsEveryFileBack()
    {
        using var temp = TestDirectory.Create();
        var first = WritePng(Path.Combine(temp.Path, "first.png"), seed: 1);
        var second = WritePng(Path.Combine(temp.Path, "second.png"), seed: 2);
        var originals = new[] { File.ReadAllBytes(first), File.ReadAllBytes(second) };
        var service = Service(temp.Path, out var recovery, runTool: RecompressPng);

        var result = service.Repack([first, second], new RepackOptions());

        Assert.Equal(2, result.RepackedCount);
        Assert.All(result.Files, file => Assert.True(file.BytesAfter < file.BytesBefore));
        Assert.Equal(result.Files.Sum(file => file.BytesBefore - file.BytesAfter), result.BytesSaved);
        Assert.True(new FileInfo(first).Length < originals[0].Length);
        AssertSamePixels(originals[0], first);
        Assert.Equal(2, recovery.ListRestorableBatch(result.BatchId).Count);

        Assert.Equal((2, 0), service.Undo(result.BatchId));
        Assert.Equal(originals[0], File.ReadAllBytes(first));
        Assert.Equal(originals[1], File.ReadAllBytes(second));
    }

    // V140-346: with "Keep the original modified date" on, a repack keeps the file's date.
    [Fact]
    public void Repack_WithKeepModifiedDateOn_KeepsTheFilesDate()
    {
        using var temp = TestDirectory.Create();
        var path = WritePng(Path.Combine(temp.Path, "scan.png"), seed: 3);
        var old = new DateTime(2018, 7, 6, 5, 4, 3, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, old);
        var service = Service(temp.Path, out _, runTool: RecompressPng);

        ModifiedDatePolicy.TestOverride.Value = true;
        try
        {
            Assert.Equal(1, service.Repack([path], new RepackOptions()).RepackedCount);
        }
        finally
        {
            ModifiedDatePolicy.TestOverride.Value = null;
        }

        Assert.Equal(old.Ticks / TimeSpan.TicksPerSecond, File.GetLastWriteTimeUtc(path).Ticks / TimeSpan.TicksPerSecond);
    }

    [Fact]
    public void Repack_WhenTheCopyDecodesDifferently_KeepsTheOriginal()
    {
        using var temp = TestDirectory.Create();
        var path = WritePng(Path.Combine(temp.Path, "photo.png"), seed: 3);
        var original = File.ReadAllBytes(path);
        var service = Service(temp.Path, out var recovery, runTool: (_, arguments, _) =>
        {
            using var changed = Gradient(48, 32, seed: 4);
            changed.Settings.SetDefine(MagickFormat.Png, "compression-level", "9");
            changed.Write(Output(arguments), MagickFormat.Png);
            return ExportEncoderServiceTests.Completed();
        });

        var result = service.Repack([path], new RepackOptions());

        Assert.Equal(RepackOutcome.PixelsChanged, Assert.Single(result.Files).Outcome);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(recovery.ListRestorableBatch(result.BatchId));
    }

    [Fact]
    public void Repack_WhenTheCopyIsNoSmaller_KeepsTheOriginal()
    {
        using var temp = TestDirectory.Create();
        var path = WritePng(Path.Combine(temp.Path, "photo.png"), seed: 5);
        var original = File.ReadAllBytes(path);
        var service = Service(temp.Path, out _, runTool: (_, arguments, _) =>
        {
            File.Copy(Input(arguments), Output(arguments));
            return ExportEncoderServiceTests.Completed();
        });

        var file = Assert.Single(service.Repack([path], new RepackOptions()).Files);

        Assert.Equal(RepackOutcome.NotSmaller, file.Outcome);
        Assert.Equal(0, file.BytesSaved);
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void Repack_WhenTheToolIsNotStaged_SkipsTheFileAndRunsNothing()
    {
        using var temp = TestDirectory.Create();
        var path = WritePng(Path.Combine(temp.Path, "photo.png"), seed: 6);
        var ran = false;
        var service = Service(
            temp.Path,
            out _,
            runTool: (_, _, _) =>
            {
                ran = true;
                return ExportEncoderServiceTests.Completed();
            },
            inspectEncoder: ExportEncoderServiceTests.MissingEncoder);

        var file = Assert.Single(service.Repack([path], new RepackOptions()).Files);

        Assert.Equal(RepackOutcome.ToolMissing, file.Outcome);
        Assert.Contains("oxipng", file.Detail, StringComparison.Ordinal);
        Assert.False(ran);
    }

    [Fact]
    public void Repack_WhenTheFileChangesWhileTheToolRuns_LeavesItAlone()
    {
        using var temp = TestDirectory.Create();
        var path = WritePng(Path.Combine(temp.Path, "photo.png"), seed: 7);
        var service = Service(temp.Path, out var recovery, runTool: (exe, arguments, timeout) =>
        {
            File.AppendAllText(path, "edited elsewhere");
            return RecompressPng(exe, arguments, timeout);
        });

        var file = Assert.Single(service.Repack([path], new RepackOptions()).Files);
        var edited = File.ReadAllBytes(path);

        Assert.Equal(RepackOutcome.Failed, file.Outcome);
        Assert.True(edited.AsSpan().EndsWith("edited elsewhere"u8));
        Assert.Empty(recovery.ListRecent());
    }

    [Fact]
    public void Repack_ReadOnlyFile_IsLeftAlone()
    {
        using var temp = TestDirectory.Create();
        var path = WritePng(Path.Combine(temp.Path, "photo.png"), seed: 8);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            var service = Service(temp.Path, out _, runTool: RecompressPng);

            var file = Assert.Single(service.Repack([path], new RepackOptions()).Files);

            Assert.Equal(RepackOutcome.Failed, file.Outcome);
            Assert.Equal(Strings.RepackFileReadOnly, file.Detail);
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Fact]
    public void Repack_GoesByTheFileContents_NotItsName()
    {
        using var temp = TestDirectory.Create();
        var path = WritePng(Path.Combine(temp.Path, "actually-a-png.jpg"), seed: 9);
        IReadOnlyList<string>? seen = null;
        var service = Service(temp.Path, out _, runTool: (exe, arguments, timeout) =>
        {
            seen = arguments;
            return RecompressPng(exe, arguments, timeout);
        });

        var file = Assert.Single(service.Repack([path], new RepackOptions()).Files);

        Assert.Equal(RepackOutcome.Repacked, file.Outcome);
        Assert.Equal(["-o", "4"], seen!.Take(2));
    }

    [Fact]
    public void Repack_SkipsAFileThatIsNoPicture()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "notes.png");
        File.WriteAllText(path, "not a picture");
        var service = Service(temp.Path, out _, runTool: RecompressPng);

        Assert.Equal(RepackOutcome.Unsupported, Assert.Single(service.Repack([path], new RepackOptions()).Files).Outcome);
    }

    [Fact]
    public void Repack_CanceledPartWay_StopsBeforeTheNextFile_AndTheFilesAlreadyDoneCanStillBeUndone()
    {
        using var temp = TestDirectory.Create();
        var first = WritePng(Path.Combine(temp.Path, "first.png"), seed: 10);
        var second = WritePng(Path.Combine(temp.Path, "second.png"), seed: 11);
        var originals = new[] { File.ReadAllBytes(first), File.ReadAllBytes(second) };
        using var cancel = new CancellationTokenSource();
        var service = Service(temp.Path, out _, runTool: RecompressPng);

        var result = service.Repack([first, second], new RepackOptions(), new CancelAfterFirst(cancel), cancel.Token);

        Assert.True(result.Canceled);
        Assert.Equal(RepackOutcome.Repacked, Assert.Single(result.Files).Outcome);
        Assert.Equal(originals[1], File.ReadAllBytes(second));
        Assert.True(service.CanUndo(result.BatchId));
        Assert.Equal((1, 0), service.Undo(result.BatchId));
        Assert.Equal(originals[0], File.ReadAllBytes(first));
    }

    [Fact]
    public void Repack_CanceledBeforeItStarts_TouchesNothing()
    {
        using var temp = TestDirectory.Create();
        var path = WritePng(Path.Combine(temp.Path, "photo.png"), seed: 12);
        var original = File.ReadAllBytes(path);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var service = Service(temp.Path, out _, runTool: RecompressPng);

        var result = service.Repack([path], new RepackOptions(), cancellationToken: canceled.Token);

        Assert.True(result.Canceled);
        Assert.Empty(result.Files);
        Assert.False(service.CanUndo(result.BatchId));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void Repack_WithBackupsOff_RepacksButCannotUndo()
    {
        using var temp = TestDirectory.Create();
        var path = WritePng(Path.Combine(temp.Path, "photo.png"), seed: 13);
        var service = Service(temp.Path, out _, runTool: RecompressPng, backup: _ => null);

        var result = service.Repack([path], new RepackOptions());

        Assert.Equal(1, result.RepackedCount);
        Assert.False(service.CanUndo(result.BatchId));
    }

    private sealed class CancelAfterFirst(CancellationTokenSource cancel) : IProgress<RepackProgress>
    {
        public void Report(RepackProgress value) => cancel.Cancel();
    }

    [Fact]
    public void Arguments_KeepMetadataUnlessStripIsChosen()
    {
        Assert.Equal(["-o", "4", "--quiet", "--out", "o", "--", "i"], LosslessRepackService.BuildPngArguments(new RepackOptions(), "i", "o"));
        Assert.Equal(["-o", "4", "--strip", "safe", "--quiet", "--out", "o", "--", "i"],
            LosslessRepackService.BuildPngArguments(new RepackOptions(StripMetadata: true), "i", "o"));
        Assert.Equal(["-copy", "all", "-optimize", "-outfile", "o", "i"], LosslessRepackService.BuildJpegArguments(new RepackOptions(), "i", "o"));
        Assert.Equal(["-copy", "icc", "-optimize", "-progressive", "-outfile", "o", "i"],
            LosslessRepackService.BuildJpegArguments(new RepackOptions(StripMetadata: true, ProgressiveJpeg: true), "i", "o"));
    }

    [Fact]
    public void Repack_PngWithAColorProfile_KeepsIt_OrLeavesTheFileAlone()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "profiled.png");
        using (var image = Gradient(48, 32, seed: 21))
        {
            image.SetProfile(ColorProfiles.AppleRGB);
            image.Settings.SetDefine(MagickFormat.Png, "compression-level", "0");
            image.Write(path, MagickFormat.Png);
        }

        var original = File.ReadAllBytes(path);
        var dropping = Service(temp.Path, out var recovery, runTool: (_, arguments, _) =>
        {
            using var copy = new MagickImage(Input(arguments));
            copy.RemoveProfile("icc");
            copy.Settings.SetDefine(MagickFormat.Png, "compression-level", "9");
            copy.Write(Output(arguments), MagickFormat.Png);
            return ExportEncoderServiceTests.Completed();
        });

        var dropped = Assert.Single(dropping.Repack([path], new RepackOptions(StripMetadata: true)).Files);

        Assert.Equal(RepackOutcome.WouldLoseMetadata, dropped.Outcome);
        Assert.Equal(Strings.RepackWouldLoseMetadata, dropped.Detail);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(recovery.ListRecent());

        var keeping = Service(temp.Path, out _, runTool: RecompressPng);
        Assert.Equal(RepackOutcome.Repacked, Assert.Single(keeping.Repack([path], new RepackOptions()).Files).Outcome);
        using var written = new MagickImage(path);
        Assert.Equal(ColorProfiles.AppleRGB.ToByteArray(), written.GetProfile("icc")?.ToByteArray());
    }

    [Fact]
    public void Repack_PngWithTheStandardSrgbProfile_MayTradeItForTheSrgbChunk()
    {
        var oxipng = ExportEncoderRuntime.Inspect(ExportEncoderKind.Oxipng);
        Assert.SkipUnless(oxipng.Available, "oxipng isn't staged in this checkout; run scripts\\Prepare-EncoderBundle.ps1.");
        var srgb = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "spool", "drivers", "color", "sRGB Color Space Profile.icm");
        Assert.SkipUnless(File.Exists(srgb), "Windows' sRGB profile isn't installed here.");
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "photo.png");
        using (var image = Gradient(120, 80, seed: 24))
        {
            image.SetProfile(new ColorProfile(File.ReadAllBytes(srgb)));
            image.Settings.SetDefine(MagickFormat.Png, "preserve-iCCP", "true");
            image.Settings.SetDefine(MagickFormat.Png, "compression-level", "0");
            image.Write(path, MagickFormat.Png);
        }

        Assert.Contains("iCCP", LosslessRepackService.ReadPngChunks(path));
        var service = new LosslessRepackService(Recovery(temp.Path), Backup(temp.Path));

        var file = Assert.Single(service.Repack([path], new RepackOptions(StripMetadata: true)).Files);

        Assert.Equal(RepackOutcome.Repacked, file.Outcome);
        Assert.Contains("sRGB", LosslessRepackService.ReadPngChunks(path));
    }

    [Fact]
    public void Repack_JpegWhoseCopyDropsTheColorProfileOrWhatFollowsThePicture_IsLeftAlone()
    {
        using var temp = TestDirectory.Create();
        var profiled = Path.Combine(temp.Path, "profiled.jpg");
        var extended = Path.Combine(temp.Path, "extended.jpg");
        using (var image = Gradient(64, 48, seed: 22))
        {
            image.Quality = 90;
            image.Settings.SetDefine(MagickFormat.Jpeg, "optimize-coding", false);
            image.Write(extended, MagickFormat.Jpeg);
            image.SetProfile(ColorProfiles.AppleRGB);
            image.Write(profiled, MagickFormat.Jpeg);
        }

        // A second picture behind the first, where a gain map or a motion photo's video sits.
        File.AppendAllBytes(extended, File.ReadAllBytes(extended));
        var originals = new[] { File.ReadAllBytes(profiled), File.ReadAllBytes(extended) };
        var recovery = Recovery(temp.Path);
        var service = new LosslessRepackService(
            recovery,
            Backup(temp.Path),
            kind => ExportEncoderServiceTests.StagedEncoder(Path.Combine(temp.Path, "tools"), kind),
            () => new JpegTranRuntimeStatus(true, Path.Combine(temp.Path, "jpegtran.exe"), "test", "test", null, "test"),
            (_, arguments, _) =>
            {
                File.WriteAllBytes(arguments[^2], FirstPictureWithoutColorProfile(File.ReadAllBytes(arguments[^1])));
                return ExportEncoderServiceTests.Completed();
            });

        var result = service.Repack([profiled, extended], new RepackOptions());

        Assert.All(result.Files, file => Assert.Equal(RepackOutcome.WouldLoseMetadata, file.Outcome));
        Assert.Equal(originals[0], File.ReadAllBytes(profiled));
        Assert.Equal(originals[1], File.ReadAllBytes(extended));
        Assert.Empty(recovery.ListRecent());
    }

    [Fact]
    public void Repack_JpegWithTheStagedJpegTran_KeepsTheColorProfileWhenStripping()
    {
        var jpegtran = JpegTranRuntime.Inspect();
        Assert.SkipUnless(jpegtran.Available, "jpegtran isn't staged in this checkout; run scripts\\Prepare-JpegTranBundle.ps1.");
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "photo.jpg");
        using (var image = Gradient(160, 120, seed: 23))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Artist, "Someone");
            image.SetProfile(exif);
            image.SetProfile(ColorProfiles.AppleRGB);
            image.Quality = 90;
            image.Settings.SetDefine(MagickFormat.Jpeg, "optimize-coding", false);
            image.Write(path, MagickFormat.Jpeg);
        }

        var service = new LosslessRepackService(Recovery(temp.Path), Backup(temp.Path));

        var file = Assert.Single(service.Repack([path], new RepackOptions(StripMetadata: true)).Files);

        Assert.Equal(RepackOutcome.Repacked, file.Outcome);
        using var written = new MagickImage(path);
        Assert.Equal(ColorProfiles.AppleRGB.ToByteArray(), written.GetProfile("icc")?.ToByteArray());
        Assert.Null(written.GetExifProfile());
    }

    [Fact]
    public void Repack_LossyWebP_IsSkipped()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "lossy.webp");
        using (var image = Gradient(48, 32, seed: 11))
        {
            image.Quality = 80;
            image.Write(path, MagickFormat.WebP);
        }

        var service = Service(temp.Path, out _, runTool: RecompressPng);

        var file = Assert.Single(service.Repack([path], new RepackOptions()).Files);
        Assert.Equal(RepackOutcome.Unsupported, file.Outcome);
        Assert.Equal(Strings.RepackWebPNotLossless, file.Detail);
    }

    [Fact]
    public void Repack_LosslessWebPWithMetadata_KeepsItsMetadataAndPixels()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "lossless.webp");
        var xmp = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"/></x:xmpmeta>"u8.ToArray();
        using (var image = Gradient(96, 64, seed: 12))
        {
            image.SetProfile(new XmpProfile(xmp));
            image.Quality = 0;
            image.Settings.SetDefine(MagickFormat.WebP, "lossless", true);
            image.Settings.SetDefine(MagickFormat.WebP, "method", "0");
            image.Write(path, MagickFormat.WebP);
        }

        var original = File.ReadAllBytes(path);
        var ran = false;
        var service = Service(temp.Path, out _, runTool: (_, _, _) =>
        {
            ran = true;
            return ExportEncoderServiceTests.Completed();
        });

        var file = Assert.Single(service.Repack([path], new RepackOptions()).Files);

        Assert.False(ran);
        Assert.Equal(RepackOutcome.Repacked, file.Outcome);
        AssertSamePixels(original, path);
        using var written = new MagickImage(path);
        Assert.Equal(xmp, written.GetXmpProfile()?.ToByteArray());
    }

    [Fact]
    public void Repack_AnimatedGif_KeepsEveryFrameAndDelay()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "moving.gif");
        using (var frames = new MagickImageCollection())
        {
            for (var index = 0; index < 4; index++)
            {
                var frame = ExportEncoderServiceTests.SolidImage(64, 48, 0x10, 0x60, 0xA0);
                frame.Draw(new ImageMagick.Drawing.DrawableFillColor(MagickColors.Yellow), new ImageMagick.Drawing.DrawableRectangle(index * 10, 10, index * 10 + 8, 18));
                frame.AnimationDelay = (uint)(20 + index);
                frames.Add(frame);
            }

            frames.Write(path, MagickFormat.Gif);
        }

        var original = File.ReadAllBytes(path);
        var service = Service(temp.Path, out _, runTool: RecompressPng);

        var file = Assert.Single(service.Repack([path], new RepackOptions()).Files);

        Assert.Equal(RepackOutcome.Repacked, file.Outcome);
        var copy = Path.Combine(temp.Path, "original.gif");
        File.WriteAllBytes(copy, original);
        Assert.True(LosslessRepackService.SamePixels(copy, path, coalesce: true));
    }

    [Fact]
    public void Repack_PngWithTheStagedOxipng_KeepsPixelsAndText()
    {
        var oxipng = ExportEncoderRuntime.Inspect(ExportEncoderKind.Oxipng);
        Assert.SkipUnless(oxipng.Available, "oxipng isn't staged in this checkout; run scripts\\Prepare-EncoderBundle.ps1.");
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "photo.png");
        using (var image = Gradient(120, 80, seed: 13))
        {
            image.Comment = "kept by the re-pack";
            image.Settings.SetDefine(MagickFormat.Png, "compression-level", "0");
            image.Write(path, MagickFormat.Png);
        }

        var original = File.ReadAllBytes(path);
        var service = new LosslessRepackService(Recovery(temp.Path), Backup(temp.Path));

        var file = Assert.Single(service.Repack([path], new RepackOptions()).Files);

        Assert.Equal(RepackOutcome.Repacked, file.Outcome);
        AssertSamePixels(original, path);
        using var written = new MagickImage(path);
        Assert.Equal("kept by the re-pack", written.Comment);
    }

    [Fact]
    public void Repack_JpegWithTheStagedJpegTran_KeepsPixelsAndExif_AndCanMakeItProgressive()
    {
        var jpegtran = JpegTranRuntime.Inspect();
        Assert.SkipUnless(jpegtran.Available, "jpegtran isn't staged in this checkout; run scripts\\Prepare-JpegTranBundle.ps1.");
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "photo.jpg");
        using (var image = Gradient(160, 120, seed: 14))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Artist, "Someone");
            image.SetProfile(exif);
            image.Quality = 90;
            image.Settings.SetDefine(MagickFormat.Jpeg, "optimize-coding", false);
            image.Write(path, MagickFormat.Jpeg);
        }

        var original = File.ReadAllBytes(path);
        var service = new LosslessRepackService(Recovery(temp.Path), Backup(temp.Path));

        var file = Assert.Single(service.Repack([path], new RepackOptions(ProgressiveJpeg: true)).Files);

        Assert.Equal(RepackOutcome.Repacked, file.Outcome);
        AssertSamePixels(original, path);
        using var written = new MagickImage(path);
        Assert.Equal("Someone", written.GetExifProfile()?.GetValue(ExifTag.Artist)?.Value);
        Assert.Equal(Interlace.Jpeg, written.Interlace);
    }

    [Fact]
    public void Repack_LosslessWebPWithTheStagedCwebp_KeepsPixels()
    {
        var cwebp = ExportEncoderRuntime.Inspect(ExportEncoderKind.Cwebp);
        Assert.SkipUnless(cwebp.Available, "cwebp isn't staged in this checkout; run scripts\\Prepare-EncoderBundle.ps1.");
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "lossless.webp");
        using (var image = Gradient(96, 64, seed: 15))
        {
            image.Alpha(AlphaAction.Set);
            image.Quality = 0;
            image.Settings.SetDefine(MagickFormat.WebP, "lossless", true);
            image.Settings.SetDefine(MagickFormat.WebP, "method", "0");
            image.Settings.SetDefine(MagickFormat.WebP, "exact", true);
            image.Write(path, MagickFormat.WebP);
        }

        var original = File.ReadAllBytes(path);
        var service = new LosslessRepackService(Recovery(temp.Path), Backup(temp.Path));

        var file = Assert.Single(service.Repack([path], new RepackOptions()).Files);

        Assert.Contains(file.Outcome, new[] { RepackOutcome.Repacked, RepackOutcome.NotSmaller });
        AssertSamePixels(original, path);
    }

    private static LosslessRepackService Service(
        string root,
        out RecoveryCenterService recovery,
        RepackToolRunner runTool,
        Func<ExportEncoderKind, ExportEncoderStatus>? inspectEncoder = null,
        Func<string, string?>? backup = null)
    {
        recovery = Recovery(root);
        var tools = Path.Combine(root, "tools");
        return new LosslessRepackService(
            recovery,
            backup ?? Backup(root),
            inspectEncoder ?? (kind => ExportEncoderServiceTests.StagedEncoder(tools, kind)),
            () => JpegTranRuntimeStatus.Missing("not in this test"),
            runTool);
    }

    private static RecoveryCenterService Recovery(string root)
        => new(getStorageRoot: () => Directory.CreateDirectory(Path.Combine(root, "recovery")).FullName);

    private static Func<string, string?> Backup(string root)
        => path =>
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "backups")).FullName;
            var copy = Path.Combine(folder, Guid.NewGuid().ToString("N") + Path.GetExtension(path));
            File.Copy(path, copy);
            return copy;
        };

    // Stands in for oxipng: the same pixels, written with the strongest zlib setting.
    private static BoundedProcessResult RecompressPng(string executable, IReadOnlyList<string> arguments, int timeout)
    {
        using var image = new MagickImage(Input(arguments));
        image.Settings.SetDefine(MagickFormat.Png, "compression-level", "9");
        image.Write(Output(arguments), MagickFormat.Png);
        return ExportEncoderServiceTests.Completed();
    }

    private static string Input(IReadOnlyList<string> arguments) => arguments[^1];

    // Stands in for jpegtran: the same picture data, without the color profile or anything after the picture.
    private static byte[] FirstPictureWithoutColorProfile(byte[] jpeg)
    {
        using var output = new MemoryStream();
        output.Write(jpeg, 0, 2);
        var at = 2;
        while (jpeg[at + 1] != 0xDA)
        {
            var length = (jpeg[at + 2] << 8) | jpeg[at + 3];
            if (!(jpeg[at + 1] == 0xE2 && jpeg.AsSpan(at + 4).StartsWith("ICC_PROFILE\0"u8)))
                output.Write(jpeg, at, 2 + length);
            at += 2 + length;
        }

        var end = at + jpeg.AsSpan(at).IndexOf(new byte[] { 0xFF, 0xD9 }) + 2;
        output.Write(jpeg, at, end - at);
        return output.ToArray();
    }

    private static string Output(IReadOnlyList<string> arguments) => arguments.SkipWhile(argument => argument != "--out").ElementAt(1);

    private static string WritePng(string path, int seed)
    {
        using var image = Gradient(48, 32, seed);
        image.Settings.SetDefine(MagickFormat.Png, "compression-level", "0");
        image.Write(path, MagickFormat.Png);
        return path;
    }

    private static MagickImage Gradient(uint width, uint height, int seed)
    {
        var pixels = new byte[width * height * 3];
        for (var index = 0; index < pixels.Length; index++)
            pixels[index] = (byte)((index / 3 % width) * 5 + (index / 3 / width) * 3 + seed * 17 + index % 3 * 40);
        return new MagickImage(pixels, new PixelReadSettings(width, height, StorageType.Char, PixelMapping.RGB));
    }

    private static void AssertSamePixels(byte[] original, string path)
    {
        using var temp = TestDirectory.Create();
        var copy = Path.Combine(temp.Path, "original" + Path.GetExtension(path));
        File.WriteAllBytes(copy, original);
        Assert.True(LosslessRepackService.SamePixels(copy, path, coalesce: false));
    }
}
