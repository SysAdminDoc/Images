using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class JpegTranTransformServiceTests
{
    [Fact]
    public void RunProcess_StartsJpegTranInsideAJobThatAllowsNoSecondProcess()
    {
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");

        var result = JpegTranTransformService.RunProcess(cmd, ["/c", "cmd.exe /c echo inner-ran"], 10_000);

        Assert.False(result.TimedOut);
        Assert.DoesNotContain("inner-ran", result.StandardOutput, StringComparison.Ordinal);
    }

    // V140-355: jpegtran runs offline in a container of its own, which can't open the user's files.
    [Fact]
    public void RunProcess_StartsJpegTranInItsOwnContainer_WhichCantReadTheUsersFiles()
    {
        using var temp = TestDirectory.Create();
        var secret = temp.WriteFile("secret.txt", "user-secret-text");
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");

        var result = JpegTranTransformService.RunProcess(cmd, ["/c", $"type {secret} & echo container-ran"], 10_000);

        Assert.False(result.TimedOut);
        Assert.Contains("container-ran", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("user-secret-text", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public void ReplaceAtomically_WhenTheReplaceStopsAfterMovingThePhotoAside_KeepsThePhoto()
    {
        using var temp = TestDirectory.Create();
        var photo = temp.WriteFile("photo.jpg", "original");
        var output = temp.WriteFile("turned.jpg", "turned");
        var backup = Path.Combine(temp.Path, "photo.backup.jpg");

        // ReplaceFileW error 1177: the photo already sits under the backup name.
        Assert.Throws<IOException>(() => JpegTranTransformService.ReplaceAtomically(output, photo, backup, (_, replaced, backupName) =>
        {
            File.Move(replaced, backupName);
            throw new IOException("Unable to move the replacement file.", unchecked((int)0x80070499));
        }));

        Assert.Equal("original", File.ReadAllText(photo));
        Assert.False(File.Exists(backup));
    }

    [Fact]
    public void BuildCropArguments_CopiesAllMetadataAndUsesOutfile()
    {
        var args = JpegTranTransformService.BuildCropArguments(
            new PixelSelection(16, 32, 48, 64),
            @"C:\temp\out.jpg",
            @"C:\temp\source.jpg");

        Assert.Equal(
            [
                "-copy",
                "all",
                "-perfect",
                "-crop",
                "48x64+16+32",
                "-outfile",
                @"C:\temp\out.jpg",
                @"C:\temp\source.jpg"
            ],
            args);
    }

    [Fact]
    public void BuildRotateArguments_CopiesAllMetadataAndUsesOutfile()
    {
        var args = JpegTranTransformService.BuildRotateArguments(
            LosslessJpegRotation.Rotate90,
            @"C:\temp\rotated.jpg",
            @"C:\temp\source.jpg");

        Assert.Equal(
            [
                "-copy",
                "all",
                "-perfect",
                "-rotate",
                "90",
                "-outfile",
                @"C:\temp\rotated.jpg",
                @"C:\temp\source.jpg"
            ],
            args);
    }

    [Theory]
    [InlineData("crop", 0, 0, 16, 16, "-perfect")]
    [InlineData("crop", 1, 1, 40, 40, "-perfect")]
    [InlineData("rotate", 0, 0, 48, 32, "-perfect")]
    [InlineData("rotate", 0, 0, 48, 33, "-trim")]
    public void EveryCall_SaysWhatToDoWithPartialEdgeBlocks(string kind, int x, int y, int width, int height, string expected)
    {
        using var temp = TestDirectory.Create();
        var (imageWidth, imageHeight) = kind == "crop" ? (64, 64) : (width, height);
        var source = WriteJpeg(temp.Path, "source.jpg", (uint)imageWidth, (uint)imageHeight, MagickColors.Red);
        IReadOnlyList<string> captured = [];
        JpegTranProcessResult Capture(string executable, IReadOnlyList<string> arguments, int timeout)
        {
            captured = arguments;
            return new JpegTranProcessResult(1, "", "stopped after reading the arguments");
        }

        _ = kind == "crop"
            ? JpegTranTransformService.TryApplyExactCrop(source, new PixelSelection(x, y, width, height), imageWidth, imageHeight, RuntimeFor(temp), Capture, allowTrim: true)
            : JpegTranTransformService.TryApplyExactRotation(source, LosslessJpegRotation.Rotate90, imageWidth, imageHeight, RuntimeFor(temp), Capture, allowTrim: true);

        Assert.Equal(expected, Assert.Single(captured, argument => argument is "-trim" or "-perfect"));
        Assert.True(captured.ToList().IndexOf(expected) < captured.ToList().IndexOf($"-{kind}"));
    }

    [Fact]
    public void TryApplyExactCrop_WhenRuntimeAvailable_ReplacesSourceAndCleansTempFiles()
    {
        using var temp = TestDirectory.Create();
        var source = WriteJpeg(temp.Path, "source.jpg", 32, 32, MagickColors.Red);
        var originalBytes = File.ReadAllBytes(source);
        var runtime = RuntimeFor(temp);
        IReadOnlyList<string>? capturedArgs = null;

        var result = JpegTranTransformService.TryApplyExactCrop(
            source,
            new PixelSelection(0, 0, 16, 16),
            imageWidth: 32,
            imageHeight: 32,
            runtime,
            (_, args, _) =>
            {
                capturedArgs = args.ToList();
                WriteJpeg(PathFromOutfile(args), 16, 16, MagickColors.Blue);
                return new JpegTranProcessResult(0, "", "");
            });

        Assert.True(result.Attempted);
        Assert.True(result.Applied);
        Assert.NotEqual(originalBytes, File.ReadAllBytes(source));
        Assert.Equal((16, 16), ReadImageSize(source));
        var args = Assert.IsAssignableFrom<IReadOnlyList<string>>(capturedArgs);
        Assert.Contains("-crop", args);
        Assert.Contains("16x16+0+0", args);
        Assert.Empty(Directory.EnumerateFiles(temp.Path, ".images-jpegtran-*", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public void TryApplyExactRotation_WhenRuntimeAvailable_ReplacesSourceAndCleansTempFiles()
    {
        using var temp = TestDirectory.Create();
        var source = WriteJpeg(temp.Path, "source.jpg", 32, 48, MagickColors.Red);
        var originalBytes = File.ReadAllBytes(source);
        var runtime = RuntimeFor(temp);
        IReadOnlyList<string>? capturedArgs = null;

        var result = JpegTranTransformService.TryApplyExactRotation(
            source,
            LosslessJpegRotation.Rotate90,
            imageWidth: 32,
            imageHeight: 48,
            runtime,
            (_, args, _) =>
            {
                capturedArgs = args.ToList();
                WriteJpeg(PathFromOutfile(args), 48, 32, MagickColors.Blue);
                return new JpegTranProcessResult(0, "", "");
            });

        Assert.True(result.Attempted);
        Assert.True(result.Applied);
        Assert.NotEqual(originalBytes, File.ReadAllBytes(source));
        Assert.Equal((48, 32), ReadImageSize(source));
        var args = Assert.IsAssignableFrom<IReadOnlyList<string>>(capturedArgs);
        Assert.Contains("-rotate", args);
        Assert.Contains("90", args);
        Assert.Empty(Directory.EnumerateFiles(temp.Path, ".images-jpegtran-*", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public void TryApplyExactRotation_WhenRotationNeedsTrim_DoesNotRunJpegTran()
    {
        using var temp = TestDirectory.Create();
        var source = WriteJpeg(temp.Path, "source.jpg", 48, 33, MagickColors.Red);
        var runtime = RuntimeFor(temp);
        var invoked = false;

        var result = JpegTranTransformService.TryApplyExactRotation(
            source,
            LosslessJpegRotation.Rotate90,
            imageWidth: 48,
            imageHeight: 33,
            runtime,
            (_, _, _) =>
            {
                invoked = true;
                return new JpegTranProcessResult(0, "", "");
            });

        Assert.False(result.Attempted);
        Assert.False(result.Applied);
        Assert.False(invoked);
        Assert.Equal((48, 33), ReadImageSize(source));
    }

    [Fact]
    public void TryApplyExactRotation_WhenTrimConfirmed_RunsJpegTranWithTrim()
    {
        using var temp = TestDirectory.Create();
        var source = WriteJpeg(temp.Path, "source.jpg", 48, 33, MagickColors.Red);
        var runtime = RuntimeFor(temp);
        IReadOnlyList<string>? capturedArgs = null;

        var result = JpegTranTransformService.TryApplyExactRotation(
            source,
            LosslessJpegRotation.Rotate90,
            imageWidth: 48,
            imageHeight: 33,
            runtime,
            (_, args, _) =>
            {
                capturedArgs = args.ToList();
                WriteJpeg(PathFromOutfile(args), 32, 48, MagickColors.Blue);
                return new JpegTranProcessResult(0, "", "");
            },
            allowTrim: true);

        Assert.True(result.Attempted);
        Assert.True(result.Applied);
        Assert.Contains("confirmed MCU trim", result.Message);
        var args = Assert.IsAssignableFrom<IReadOnlyList<string>>(capturedArgs);
        Assert.Contains("-trim", args);
        Assert.Equal((32, 48), ReadImageSize(source));
    }

    [Fact]
    public void TryApplyExactCrop_WhenSelectionNeedsTrim_DoesNotRunJpegTran()
    {
        using var temp = TestDirectory.Create();
        var source = WriteJpeg(temp.Path, "source.jpg", 32, 32, MagickColors.Red);
        var runtime = RuntimeFor(temp);
        var invoked = false;

        var result = JpegTranTransformService.TryApplyExactCrop(
            source,
            new PixelSelection(1, 0, 16, 16),
            imageWidth: 32,
            imageHeight: 32,
            runtime,
            (_, _, _) =>
            {
                invoked = true;
                return new JpegTranProcessResult(0, "", "");
            });

        Assert.False(result.Attempted);
        Assert.False(result.Applied);
        Assert.False(invoked);
        Assert.Equal((32, 32), ReadImageSize(source));
    }

    [Fact]
    public void TryApplyExactCrop_WhenTrimConfirmed_RunsAlignedJpegTranCrop()
    {
        using var temp = TestDirectory.Create();
        var source = WriteJpeg(temp.Path, "source.jpg", 64, 64, MagickColors.Red);
        var runtime = RuntimeFor(temp);
        IReadOnlyList<string>? capturedArgs = null;

        var result = JpegTranTransformService.TryApplyExactCrop(
            source,
            new PixelSelection(1, 1, 63, 63),
            imageWidth: 64,
            imageHeight: 64,
            runtime,
            (_, args, _) =>
            {
                capturedArgs = args.ToList();
                WriteJpeg(PathFromOutfile(args), 48, 48, MagickColors.Blue);
                return new JpegTranProcessResult(0, "", "");
            },
            allowTrim: true);

        Assert.True(result.Attempted);
        Assert.True(result.Applied);
        Assert.Contains("confirmed MCU trim", result.Message);
        var args = Assert.IsAssignableFrom<IReadOnlyList<string>>(capturedArgs);
        Assert.Contains("48x48+16+16", args);
        Assert.Equal((48, 48), ReadImageSize(source));
    }

    [Fact]
    public void TryApplyExactCrop_WhenProcessFails_LeavesOriginalSource()
    {
        using var temp = TestDirectory.Create();
        var source = WriteJpeg(temp.Path, "source.jpg", 32, 32, MagickColors.Red);
        var originalBytes = File.ReadAllBytes(source);
        var runtime = RuntimeFor(temp);

        var result = JpegTranTransformService.TryApplyExactCrop(
            source,
            new PixelSelection(0, 0, 16, 16),
            imageWidth: 32,
            imageHeight: 32,
            runtime,
            (_, _, _) => new JpegTranProcessResult(2, "", "bad crop"));

        Assert.True(result.Attempted);
        Assert.False(result.Applied);
        Assert.Contains("bad crop", result.Message);
        Assert.Equal(originalBytes, File.ReadAllBytes(source));
        Assert.Empty(Directory.EnumerateFiles(temp.Path, ".images-jpegtran-*", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public void Crop_WorksWhenJpegTranOnlyWarns()
    {
        using var temp = TestDirectory.Create();
        var source = WriteJpeg(temp.Path, "source.jpg", 32, 32, MagickColors.Red);
        var cropped = File.ReadAllBytes(WriteJpeg(temp.Path, "cropped.jpg", 16, 16, MagickColors.Red));

        var result = JpegTranTransformService.TryApplyExactCrop(
            source,
            new PixelSelection(0, 0, 16, 16),
            imageWidth: 32,
            imageHeight: 32,
            RuntimeFor(temp),
            (_, arguments, _) =>
            {
                File.WriteAllBytes(arguments[arguments.ToList().IndexOf("-outfile") + 1], cropped);
                return new JpegTranProcessResult(2, "", "extraneous bytes before marker");
            });

        Assert.True(result.Applied, result.Message);
        Assert.Equal(16, ImageLoader.QuickDimensions(source).Item1);
    }

    [Fact]
    public void Rotate_WorksOnAPngWithAJpegName()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "picture.jpg");
        using (var image = new MagickImage(MagickColors.Red, 32, 16))
            File.WriteAllBytes(path, image.ToByteArray(MagickFormat.Png));

        ImageExportService.Overwrite(
            path,
            [new EditOperation("r", "rotate", DateTimeOffset.UtcNow, true, new Dictionary<string, string> { ["degrees"] = "90" })],
            RuntimeFor(temp),
            (_, _, _) => throw new InvalidOperationException("jpegtran can't read a PNG."));

        Assert.Equal((16, 32), ImageLoader.QuickDimensions(path));
    }

    [Fact]
    public void TryApplyExactCrop_WhenOutputValidationFails_LeavesOriginalSource()
    {
        using var temp = TestDirectory.Create();
        var source = WriteJpeg(temp.Path, "source.jpg", 32, 32, MagickColors.Red);
        var originalBytes = File.ReadAllBytes(source);
        var runtime = RuntimeFor(temp);

        var result = JpegTranTransformService.TryApplyExactCrop(
            source,
            new PixelSelection(0, 0, 16, 16),
            imageWidth: 32,
            imageHeight: 32,
            runtime,
            (_, args, _) =>
            {
                WriteJpeg(PathFromOutfile(args), 8, 8, MagickColors.Blue);
                return new JpegTranProcessResult(0, "", "");
            });

        Assert.True(result.Attempted);
        Assert.False(result.Applied);
        Assert.Contains("expected 16x16", result.Message);
        Assert.Equal(originalBytes, File.ReadAllBytes(source));
        Assert.Empty(Directory.EnumerateFiles(temp.Path, ".images-jpegtran-*", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public void Overwrite_WhenExactJpegCropAndRuntimeAvailable_UsesJpegTranPath()
    {
        using var temp = TestDirectory.Create();
        var source = WriteJpeg(temp.Path, "source.jpg", 32, 32, MagickColors.Red);
        var runtime = RuntimeFor(temp);
        var operation = new EditOperation(
            "crop",
            "crop",
            DateTimeOffset.UtcNow,
            Enabled: true,
            CropSelectionService.ToEditParameters(new PixelSelection(16, 16, 16, 16)),
            "Crop");
        var invoked = false;

        var savedPath = ImageExportService.Overwrite(
            source,
            [operation],
            runtime,
            (_, args, _) =>
            {
                invoked = true;
                Assert.Contains("16x16+16+16", args);
                WriteJpeg(PathFromOutfile(args), 16, 16, MagickColors.Green);
                return new JpegTranProcessResult(0, "", "");
            });

        Assert.True(invoked);
        Assert.Equal(Path.GetFullPath(source), savedPath);
        Assert.Equal((16, 16), ReadImageSize(source));
    }

    [Fact]
    public void Overwrite_WhenExactJpegRotationAndRuntimeAvailable_UsesJpegTranPath()
    {
        using var temp = TestDirectory.Create();
        var source = WriteJpeg(temp.Path, "source.jpg", 32, 48, MagickColors.Red);
        var runtime = RuntimeFor(temp);
        var operation = new EditOperation(
            "rotate",
            "rotate",
            DateTimeOffset.UtcNow,
            Enabled: true,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["degrees"] = "90"
            },
            "Rotate");
        var invoked = false;

        var savedPath = ImageExportService.Overwrite(
            source,
            [operation],
            runtime,
            (_, args, _) =>
            {
                invoked = true;
                Assert.Contains("-rotate", args);
                Assert.Contains("90", args);
                WriteJpeg(PathFromOutfile(args), 48, 32, MagickColors.Green);
                return new JpegTranProcessResult(0, "", "");
            });

        Assert.True(invoked);
        Assert.Equal(Path.GetFullPath(source), savedPath);
        Assert.Equal((48, 32), ReadImageSize(source));
    }

    [Fact]
    public void Overwrite_WhenConfirmedTrimJpegCrop_UsesAlignedJpegTranPath()
    {
        using var temp = TestDirectory.Create();
        var source = WriteJpeg(temp.Path, "source.jpg", 64, 64, MagickColors.Red);
        var runtime = RuntimeFor(temp);
        var operation = new EditOperation(
            "crop",
            "crop",
            DateTimeOffset.UtcNow,
            Enabled: true,
            CropSelectionService.ToEditParameters(new PixelSelection(1, 1, 63, 63)),
            "Crop");
        var invoked = false;

        var savedPath = ImageExportService.Overwrite(
            source,
            [operation],
            runtime,
            (_, args, _) =>
            {
                invoked = true;
                Assert.Contains("48x48+16+16", args);
                WriteJpeg(PathFromOutfile(args), 48, 48, MagickColors.Green);
                return new JpegTranProcessResult(0, "", "");
            },
            allowLosslessJpegTrim: true);

        Assert.True(invoked);
        Assert.Equal(Path.GetFullPath(source), savedPath);
        Assert.Equal((48, 48), ReadImageSize(source));
    }

    [Fact]
    public void Overwrite_WhenConfirmedTrimJpegRotation_UsesTrimmedJpegTranPath()
    {
        using var temp = TestDirectory.Create();
        var source = WriteJpeg(temp.Path, "source.jpg", 48, 33, MagickColors.Red);
        var runtime = RuntimeFor(temp);
        var operation = new EditOperation(
            "rotate",
            "rotate",
            DateTimeOffset.UtcNow,
            Enabled: true,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["degrees"] = "90"
            },
            "Rotate");
        var invoked = false;

        var savedPath = ImageExportService.Overwrite(
            source,
            [operation],
            runtime,
            (_, args, _) =>
            {
                invoked = true;
                Assert.Contains("-trim", args);
                WriteJpeg(PathFromOutfile(args), 32, 48, MagickColors.Green);
                return new JpegTranProcessResult(0, "", "");
            },
            allowLosslessJpegTrim: true);

        Assert.True(invoked);
        Assert.Equal(Path.GetFullPath(source), savedPath);
        Assert.Equal((32, 48), ReadImageSize(source));
    }

    [Fact]
    public void TryPlanLosslessJpegCropTrimConfirmation_WhenRuntimeAvailable_ReturnsTrimPlan()
    {
        using var temp = TestDirectory.Create();
        var source = WriteJpeg(temp.Path, "source.jpg", 64, 64, MagickColors.Red);

        var plan = ImageExportService.TryPlanLosslessJpegCropTrimConfirmation(
            source,
            new PixelSelection(1, 1, 63, 63),
            imageWidth: 64,
            imageHeight: 64,
            existingOperations: [],
            RuntimeFor(temp));

        Assert.NotNull(plan);
        Assert.True(plan.RequiresTrimConfirmation);
        Assert.Equal(new PixelSelection(16, 16, 48, 48), plan.AlignedSelection);
    }

    [Theory]
    [InlineData("4:2:0", 16, 16)]
    [InlineData("4:2:2", 16, 8)]
    [InlineData("4:4:4", 8, 8)]
    [InlineData("4:1:1", 32, 8)]
    [InlineData("1x2", 8, 16)]
    [InlineData("gray", 8, 8)]
    public void Rotation_AsksForExactlyWhatItTrims(string sampling, int blockWidth, int blockHeight)
    {
        var runtime = JpegTranRuntime.Inspect();
        Assert.SkipUnless(runtime.Available, "jpegtran isn't staged in this checkout; run scripts\\Prepare-JpegTranBundle.ps1.");
        using var temp = TestDirectory.Create();
        var source = WritePhoto(Path.Combine(temp.Path, "source.jpg"), sampling, 107, 77);
        Assert.Equal(new JpegMcuSize(blockWidth, blockHeight), JpegMetadataSegments.ReadMcuSize(source));

        foreach (var rotation in Enum.GetValues<LosslessJpegRotation>())
        {
            var path = Path.Combine(temp.Path, $"{rotation}.jpg");
            File.Copy(source, path);

            var plan = ImageExportService.TryPlanLosslessJpegRotationTrimConfirmation(path, rotation, [], runtime);
            Assert.NotNull(plan);
            Assert.Equal(rotation == LosslessJpegRotation.Rotate90 ? 0 : 107 % blockWidth, plan.TrimRight);
            Assert.Equal(rotation == LosslessJpegRotation.Rotate270 ? 0 : 77 % blockHeight, plan.TrimBottom);
            ImageExportService.Overwrite(path, [Rotate((int)rotation)], runtime, null, allowLosslessJpegTrim: true);

            // What's left is the same picture, not one that was compressed again.
            using var expected = new MagickImage(source);
            expected.Crop(new MagickGeometry(0, 0, (uint)(107 - plan.TrimRight), (uint)(77 - plan.TrimBottom)));
            expected.ResetPage();
            expected.Rotate((int)rotation);
            using var actual = new MagickImage(path);
            Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
            Assert.InRange(expected.Compare(actual, ErrorMetric.RootMeanSquared), 0, 0.02);
        }
    }

    [Theory]
    [InlineData("4:2:2", 96, 72, 90)]
    [InlineData("4:4:4", 104, 72, 180)]
    [InlineData("4:2:0", 107, 64, 90)]
    [InlineData("4:2:0", 96, 77, 270)]
    public void Rotation_AsksNothingWhenNothingIsLost(string sampling, uint width, uint height, int degrees)
    {
        var runtime = JpegTranRuntime.Inspect();
        Assert.SkipUnless(runtime.Available, "jpegtran isn't staged in this checkout; run scripts\\Prepare-JpegTranBundle.ps1.");
        using var temp = TestDirectory.Create();
        var path = WritePhoto(Path.Combine(temp.Path, "source.jpg"), sampling, width, height);

        Assert.Null(ImageExportService.TryPlanLosslessJpegRotationTrimConfirmation(path, (LosslessJpegRotation)degrees, [], runtime));
        var result = JpegTranTransformService.TryApplyExactRotation(path, (LosslessJpegRotation)degrees, (int)width, (int)height, runtime);

        Assert.True(result.Applied, result.Message);
        Assert.Equal(degrees == 180 ? ((int)width, (int)height) : ((int)height, (int)width), ReadImageSize(path));
    }

    [Fact]
    public void Crop_FollowsTheBlocksOfThePhoto()
    {
        var runtime = JpegTranRuntime.Inspect();
        Assert.SkipUnless(runtime.Available, "jpegtran isn't staged in this checkout; run scripts\\Prepare-JpegTranBundle.ps1.");
        using var temp = TestDirectory.Create();
        var wide = WritePhoto(Path.Combine(temp.Path, "wide.jpg"), "4:1:1", 128, 64);
        var small = WritePhoto(Path.Combine(temp.Path, "small.jpg"), "4:4:4", 128, 64);
        var selection = new PixelSelection(16, 8, 80, 40);

        Assert.Null(ImageExportService.TryPlanLosslessJpegCropTrimConfirmation(small, selection, 128, 64, [], runtime));
        var plan = ImageExportService.TryPlanLosslessJpegCropTrimConfirmation(wide, selection, 128, 64, [], runtime);
        Assert.Equal(new PixelSelection(32, 8, 64, 40), plan?.AlignedSelection);
        ImageExportService.Overwrite(wide, [new EditOperation("crop", "crop", DateTimeOffset.UtcNow, true, CropSelectionService.ToEditParameters(selection), "Crop")], runtime, null, allowLosslessJpegTrim: true);

        Assert.Equal((64, 40), ReadImageSize(wide));
    }

    [Fact]
    public void Crop_KeepsThePartialBlocksAtTheRightAndBottomEdge()
    {
        var runtime = JpegTranRuntime.Inspect();
        Assert.SkipUnless(runtime.Available, "jpegtran isn't staged in this checkout; run scripts\\Prepare-JpegTranBundle.ps1.");
        using var temp = TestDirectory.Create();
        var path = WritePhoto(Path.Combine(temp.Path, "source.jpg"), "4:2:0", 107, 77);

        var result = JpegTranTransformService.TryApplyExactCrop(path, new PixelSelection(32, 16, 75, 61), 107, 77, runtime);

        Assert.True(result.Applied, result.Message);
        Assert.Equal((75, 61), ReadImageSize(path));
    }

    // Greek and Japanese fit no single Windows ANSI code page, and jpegtran reads its arguments through one.
    private const string NonAnsiFolderName = "Φωτογραφίες 写真";

    [Fact]
    public void RotateAndCrop_WorkInAFolderNamedOutsideTheAnsiCodePage()
    {
        var runtime = JpegTranRuntime.Inspect();
        Assert.SkipUnless(runtime.Available, "jpegtran isn't staged in this checkout; run scripts\\Prepare-JpegTranBundle.ps1.");
        using var temp = TestDirectory.Create();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, NonAnsiFolderName)).FullName;
        var path = WritePhoto(Path.Combine(folder, "παραλία.jpg"), "4:2:0", 96, 64);

        var rotated = JpegTranTransformService.TryApplyExactRotation(path, LosslessJpegRotation.Rotate90, 96, 64, runtime);
        Assert.True(rotated.Applied, rotated.Message);
        Assert.Equal((64, 96), ReadImageSize(path));

        var cropped = JpegTranTransformService.TryApplyExactCrop(path, new PixelSelection(16, 16, 32, 48), 64, 96, runtime);
        Assert.True(cropped.Applied, cropped.Message);
        Assert.Equal((32, 48), ReadImageSize(path));
        Assert.Equal("παραλία.jpg", Path.GetFileName(Assert.Single(Directory.EnumerateFileSystemEntries(folder))));
    }

    [Fact]
    public void JpegTran_IsHandedACopyWithAPlainPath()
    {
        using var temp = TestDirectory.Create();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, NonAnsiFolderName)).FullName;
        var source = WriteJpeg(folder, "πηγή.jpg", 32, 32, MagickColors.Red);
        var seen = new List<IReadOnlyList<string>>();

        JpegTranProcessResult Run(string executable, IReadOnlyList<string> args, int timeout)
        {
            seen.Add(args.ToList());
            Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(args[^1]));
            WriteJpeg(PathFromOutfile(args), (uint)(args.Contains("-crop") ? 16 : 32), (uint)(args.Contains("-crop") ? 16 : 32), MagickColors.Blue);
            return new JpegTranProcessResult(0, "", "");
        }

        Assert.True(JpegTranTransformService.TryApplyExactRotation(source, LosslessJpegRotation.Rotate90, 32, 32, RuntimeFor(temp), Run).Applied);
        Assert.True(JpegTranTransformService.TryApplyExactCrop(source, new PixelSelection(0, 0, 16, 16), 32, 32, RuntimeFor(temp), Run).Applied);

        Assert.Equal(2, seen.Count);
        Assert.All(seen.SelectMany(args => args), argument =>
        {
            Assert.DoesNotContain(NonAnsiFolderName, argument, StringComparison.Ordinal);
            Assert.DoesNotContain("πηγή", argument, StringComparison.Ordinal);
        });
        Assert.Equal((16, 16), ReadImageSize(source));
    }

    [Fact]
    public void CleanLeftovers_PutsBackABackupWithoutItsPhoto_DeletesTheRest_AndRecordsEach()
    {
        using var temp = TestDirectory.Create();
        var recovery = new RecoveryCenterService(getStorageRoot: () => Directory.CreateDirectory(Path.Combine(temp.Path, "recovery")).FullName);
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var lost = Path.Combine(folder, "lost.jpg");
        var kept = WriteJpeg(folder, "kept.jpg", 16, 16, MagickColors.Red);
        var keptBytes = File.ReadAllBytes(kept);
        // The cut-short run's output is still there beside its backup.
        var cutShort = JpegTranTransformService.NewRunId();
        var lostBackup = Path.Combine(folder, JpegTranTransformService.BackupName(lost, cutShort));
        var keptBackup = Path.Combine(folder, JpegTranTransformService.BackupName(kept));
        var output = Path.Combine(folder, JpegTranTransformService.OutputName(cutShort));
        WriteJpeg(lostBackup, 24, 16, MagickColors.Blue);
        WriteJpeg(keptBackup, 16, 16, MagickColors.Green);
        WriteJpeg(output, 16, 16, MagickColors.Green);
        var lostBytes = File.ReadAllBytes(lostBackup);

        // Still young: another window may be in the middle of a rotate.
        Assert.Equal(0, JpegTranTransformService.CleanLeftovers(folder, recovery, DateTimeOffset.UtcNow));
        Assert.Equal(4, Directory.GetFiles(folder).Length);

        var tidied = JpegTranTransformService.CleanLeftovers(folder, recovery, DateTimeOffset.UtcNow + TimeSpan.FromHours(2));

        Assert.Equal(3, tidied);
        Assert.Equal(["kept.jpg", "lost.jpg"], Directory.GetFiles(folder).Select(Path.GetFileName).Order().ToArray());
        Assert.Equal(lostBytes, File.ReadAllBytes(lost));
        Assert.Equal(keptBytes, File.ReadAllBytes(kept));
        var records = recovery.ListRecent();
        Assert.Equal(3, records.Count);
        Assert.All(records, record => Assert.Equal(Images.Localization.Strings.JpegTranLeftoverTitle, record.Title));
        Assert.Contains(records, record => record.Kind == RecoveryOperationKind.Rename && record.CurrentPath == lost);
    }

    // V140-308: such a backup may be the only copy of a photo, so it stays where it is, and the
    // Recovery Center offers it once to put back under a name or to discard.
    [Fact]
    public void CleanLeftovers_KeepsABackupThatDoesNotSayWhichPhotoItHolds_AndOffersItOnce()
    {
        using var temp = TestDirectory.Create();
        var recovery = new RecoveryCenterService(getStorageRoot: () => Directory.CreateDirectory(Path.Combine(temp.Path, "recovery")).FullName);
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var old = WriteJpeg(folder, $".images-jpegtran-backup-{Guid.NewGuid():N}.jpg", 16, 16, MagickColors.Red);
        File.SetCreationTimeUtc(old, DateTime.UtcNow.AddDays(-3));
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-3));

        Assert.Equal(0, JpegTranTransformService.CleanLeftovers(folder, recovery, DateTimeOffset.UtcNow));
        Assert.Equal(0, JpegTranTransformService.CleanLeftovers(folder, recovery, DateTimeOffset.UtcNow));

        Assert.True(File.Exists(old));
        var offer = Assert.Single(recovery.ListRecent());
        Assert.Equal(RecoveryOperationKind.LeftoverBackup, offer.Kind);
        Assert.True(offer.CanRestoreNow);
        Assert.Equal(old, offer.CurrentPath);
        Assert.Equal(folder, Path.GetDirectoryName(offer.OriginalPath));
        Assert.EndsWith(".jpg", offer.OriginalPath, StringComparison.Ordinal);
    }

    // V140-351: the rotate finished, its backup was left behind, and the user deleted the photo
    // after. Its run's output is gone, so the tidy offers the backup instead of undoing the delete.
    [Fact]
    public void CleanLeftovers_ListsABackupWhosePhotoWasDeletedAfterTheEdit_InsteadOfPuttingItBack()
    {
        using var temp = TestDirectory.Create();
        var recovery = new RecoveryCenterService(getStorageRoot: () => Directory.CreateDirectory(Path.Combine(temp.Path, "recovery")).FullName);
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var deleted = Path.Combine(folder, "deleted.jpg");
        var backup = Path.Combine(folder, JpegTranTransformService.BackupName(deleted));
        WriteJpeg(backup, 16, 16, MagickColors.Blue);

        Assert.Equal(0, JpegTranTransformService.CleanLeftovers(folder, recovery, DateTimeOffset.UtcNow + TimeSpan.FromHours(2)));

        Assert.False(File.Exists(deleted));
        Assert.True(File.Exists(backup));
        var offer = Assert.Single(recovery.ListRecent());
        Assert.Equal(RecoveryOperationKind.LeftoverBackup, offer.Kind);
        Assert.Equal(backup, offer.CurrentPath);
        Assert.Equal(deleted, offer.OriginalPath);
    }

    // The replace stopped with the original under the backup's name, and another file took the
    // photo's name after. Files that only start like Images' names aren't its own to delete.
    [Fact]
    public void CleanLeftovers_KeepsACutShortReplacesBackup_WhenAnotherFileTookThePhotosName()
    {
        using var temp = TestDirectory.Create();
        var recovery = new RecoveryCenterService(getStorageRoot: () => Directory.CreateDirectory(Path.Combine(temp.Path, "recovery")).FullName);
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var runId = JpegTranTransformService.NewRunId();
        var taken = WriteJpeg(folder, "taken.jpg", 16, 16, MagickColors.Red);
        var backup = Path.Combine(folder, JpegTranTransformService.BackupName(taken, runId));
        WriteJpeg(backup, 24, 16, MagickColors.Blue);
        WriteJpeg(Path.Combine(folder, JpegTranTransformService.OutputName(runId)), 16, 16, MagickColors.Green);
        var original = File.ReadAllBytes(backup);
        var unrelated = new[] { ".images-jpegtran-family.jpg", ".images-jpegtran-backup-notes.txt" }.Select(name => Path.Combine(folder, name)).ToArray();
        foreach (var file in unrelated)
        {
            File.WriteAllBytes(file, [1]);
            File.SetCreationTimeUtc(file, DateTime.UtcNow.AddDays(-3));
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-3));
        }

        JpegTranTransformService.CleanLeftovers(folder, recovery, DateTimeOffset.UtcNow + TimeSpan.FromHours(2));

        Assert.Equal(original, File.ReadAllBytes(backup));
        Assert.All(unrelated, file => Assert.True(File.Exists(file)));
        Assert.Contains(recovery.ListRecent(), record => record.Kind == RecoveryOperationKind.LeftoverBackup && record.CurrentPath == backup);
    }

    [Fact]
    public void ReadMcuSize_FallsBackForADamagedFile()
    {
        using var temp = TestDirectory.Create();

        Assert.Equal(JpegMcuSize.Conservative420, JpegMetadataSegments.ReadMcuSize(temp.WriteFile("broken.jpg", "not a photo")));
        Assert.Equal(JpegMcuSize.Conservative420, JpegMetadataSegments.ReadMcuSize(Path.Combine(temp.Path, "gone.jpg")));
    }

    private static string WritePhoto(string path, string sampling, uint width, uint height)
    {
        using var image = new MagickImage(MagickColors.Navy, width, height);
        using (var sun = new MagickImage(MagickColors.Orange, width / 2, height / 3))
            image.Composite(sun, (int)width / 3, (int)height / 2, CompositeOperator.Over);
        using (var mark = new MagickImage(MagickColors.White, 30, 20))
            image.Composite(mark, 12, 9, CompositeOperator.Over);
        image.Blur(0, 2);
        image.Quality = 95;
        if (sampling == "gray")
            image.ColorType = ColorType.Grayscale;
        image.Settings.SetDefine(MagickFormat.Jpeg, "sampling-factor", sampling == "gray" ? "2x2" : sampling);
        image.Write(path, MagickFormat.Jpeg);
        return path;
    }

    private static EditOperation Rotate(int degrees)
        => new("rotate", "rotate", DateTimeOffset.UtcNow, true, new Dictionary<string, string> { ["degrees"] = $"{degrees}" }, "Rotate");

    private static JpegTranRuntimeStatus RuntimeFor(TestDirectory temp)
    {
        var exe = temp.WriteFile("jpegtran.exe", "fake");
        return new JpegTranRuntimeStatus(
            Available: true,
            ExecutablePath: exe,
            Source: "test",
            Version: "test",
            Sha256: null,
            StatusText: "jpegtran test runtime");
    }

    private static string PathFromOutfile(IReadOnlyList<string> args)
    {
        var index = Enumerable.Range(0, args.Count)
            .Where(i => string.Equals(args[i], "-outfile", StringComparison.Ordinal))
            .DefaultIfEmpty(-1)
            .First();
        Assert.True(index >= 0 && index + 1 < args.Count);
        return args[index + 1];
    }

    private static string WriteJpeg(string folder, string name, uint width, uint height, IMagickColor<float> color)
        => WriteJpeg(Path.Combine(folder, name), width, height, color);

    private static string WriteJpeg(string path, uint width, uint height, IMagickColor<float> color)
    {
        using var image = new MagickImage(color, width, height)
        {
            Format = MagickFormat.Jpeg
        };
        image.Settings.SetDefine(MagickFormat.Jpeg, "sampling-factor", "4:2:0");
        image.Write(path);
        return path;
    }

    private static (int Width, int Height) ReadImageSize(string path)
    {
        using var image = new MagickImage(path);
        return ((int)image.Width, (int)image.Height);
    }
}
