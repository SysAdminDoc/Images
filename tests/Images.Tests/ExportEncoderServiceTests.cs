using System.Diagnostics;
using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

[Collection("TimingSensitive")]
public sealed class ExportEncoderServiceTests
{
    private const string Input = @"C:\Users\Some One\Pictures\in & out; copy.png";
    private const string Output = @"D:\Exports\New folder (2)\out file.webp";
    private const int DllNotFound = unchecked((int)0xC0000135);

    [Fact]
    public void BuildArguments_Oxipng_PassesTheLevelAndEachPathAsOneArgument()
    {
        var arguments = ExportEncoderService.BuildArguments(
            ExportEncoderKind.Oxipng,
            new ExportEncoderSettings(PngOptimizationLevel: 4),
            quality: 92,
            Input,
            Output);

        Assert.Equal(["-o", "4", "--quiet", "--out", Output, "--", Input], arguments);
    }

    [Fact]
    public void BuildArguments_Cwebp_MapsQualityEffortAndLossless()
    {
        var lossy = ExportEncoderService.BuildArguments(
            ExportEncoderKind.Cwebp, new ExportEncoderSettings(WebPEffort: 6), quality: 82, Input, Output);
        var lossless = ExportEncoderService.BuildArguments(
            ExportEncoderKind.Cwebp, new ExportEncoderSettings(WebPLossless: true, WebPEffort: 1), quality: 70, Input, Output);

        Assert.Equal(["-q", "82", "-m", "6", "-mt", "-metadata", "icc", "-quiet", "-o", Output, "--", Input], lossy);
        Assert.Equal(["-lossless", "-q", "70", "-m", "1", "-mt", "-metadata", "icc", "-quiet", "-o", Output, "--", Input], lossless);
    }

    [Fact]
    public void BuildArguments_Avifenc_MapsQualitySpeedChromaAndLossless()
    {
        var subsampled = ExportEncoderService.BuildArguments(
            ExportEncoderKind.Avifenc, new ExportEncoderSettings(AvifSpeed: 4), quality: 72, Input, Output);
        var fullChroma = ExportEncoderService.BuildArguments(
            ExportEncoderKind.Avifenc, new ExportEncoderSettings(AvifSpeed: 8, AvifChroma: AvifChromaSubsampling.Yuv444), quality: 60, Input, Output);
        var lossless = ExportEncoderService.BuildArguments(
            ExportEncoderKind.Avifenc, new ExportEncoderSettings(AvifLossless: true, AvifSpeed: 2, AvifChroma: AvifChromaSubsampling.Yuv420), quality: 60, Input, Output);

        Assert.Equal(["-q", "72", "-s", "4", "-y", "420", "-o", Output, "--", Input], subsampled);
        Assert.Equal(["-q", "60", "-s", "8", "-y", "444", "-o", Output, "--", Input], fullChroma);
        Assert.Equal(["-l", "-s", "2", "-o", Output, "--", Input], lossless);
    }

    [Fact]
    public void BuildArguments_Cjxl_MapsQualityEffortAndLossless()
    {
        var lossy = ExportEncoderService.BuildArguments(
            ExportEncoderKind.Cjxl, new ExportEncoderSettings(JxlEffort: 9), quality: 90, Input, Output);
        var lossless = ExportEncoderService.BuildArguments(
            ExportEncoderKind.Cjxl, new ExportEncoderSettings(JxlLossless: true, JxlEffort: 3), quality: 90, Input, Output);

        Assert.Equal([Input, Output, "-q", "90", "-e", "9", "--quiet"], lossy);
        Assert.Equal([Input, Output, "-d", "0", "-e", "3", "--quiet"], lossless);
    }

    [Fact]
    public void BuildArguments_ClampsEveryControlToTheEncodersRange()
    {
        var settings = new ExportEncoderSettings(PngOptimizationLevel: 9, WebPEffort: -1, AvifSpeed: 20, JxlEffort: 0);

        Assert.Equal("6", ExportEncoderService.BuildArguments(ExportEncoderKind.Oxipng, settings, 92, Input, Output)[1]);
        Assert.Equal("0", ExportEncoderService.BuildArguments(ExportEncoderKind.Cwebp, settings, 92, Input, Output)[3]);
        Assert.Equal("10", ExportEncoderService.BuildArguments(ExportEncoderKind.Avifenc, settings, 92, Input, Output)[3]);
        Assert.Equal("1", ExportEncoderService.BuildArguments(ExportEncoderKind.Cjxl, settings, 0, Input, Output)[5]);
        Assert.Equal("1", ExportEncoderService.BuildArguments(ExportEncoderKind.Cjxl, settings, 0, Input, Output)[3]);
    }

    [Fact]
    public void BuildArguments_RefusesRelativePaths()
        => Assert.Throws<ArgumentException>(() => ExportEncoderService.BuildArguments(
            ExportEncoderKind.Cjxl, ExportEncoderSettings.Default, 90, "-q 1.png", Output));

    [Fact]
    public void Encode_RunsTheStagedEncoderWithTheTimeLimitAndReturnsItsFile()
    {
        using var temp = TestDirectory.Create();
        var encoder = StagedEncoder(temp.Path, ExportEncoderKind.Oxipng);
        var encoded = PngBytes(3, 2);
        string? inputSeen = null;
        int? timeoutSeen = null;

        using var image = SolidImage(3, 2);
        var bytes = ExportEncoderService.Encode(image, encoder, ExportEncoderSettings.Default, 92, (exe, arguments, timeout) =>
        {
            Assert.Equal(encoder.ExecutablePath, exe);
            timeoutSeen = timeout;
            inputSeen = arguments[^1];
            Assert.True(ExportEncoderService.HasSignature(ExportEncoderKind.Oxipng, File.ReadAllBytes(inputSeen)));
            File.WriteAllBytes(arguments[4], encoded);
            return Completed();
        });

        Assert.Equal(encoded, bytes);
        Assert.Equal(ExportEncoderService.EncodeTimeoutMilliseconds, timeoutSeen);
        Assert.NotNull(inputSeen);
        Assert.False(Directory.Exists(Path.GetDirectoryName(inputSeen)));
    }

    [Fact]
    public void Encode_WhenTheEncoderIsStoppedAtTheTimeLimit_ThrowsAndLeavesNoFiles()
    {
        using var temp = TestDirectory.Create();
        var encoder = StagedEncoder(temp.Path, ExportEncoderKind.Cwebp);
        string? outputSeen = null;

        using var image = SolidImage(3, 2);
        var error = Assert.Throws<InvalidOperationException>(() => ExportEncoderService.Encode(
            image, encoder, ExportEncoderSettings.Default, 82, (_, arguments, _) =>
            {
                outputSeen = arguments.SkipWhile(argument => argument != "-o").ElementAt(1);
                File.WriteAllBytes(outputSeen, "RIFF"u8.ToArray());
                return new BoundedProcessResult(BoundedProcessStatus.TimedOut, null, "", "");
            }));

        Assert.Contains("stopped", error.Message, StringComparison.Ordinal);
        Assert.NotNull(outputSeen);
        Assert.False(File.Exists(outputSeen));
        Assert.False(Directory.Exists(Path.GetDirectoryName(outputSeen)));
    }

    [Fact]
    public void Encode_ThroughCwebp_PutsBackExifAndXmp_AndNothingOnceTheyAreStripped()
    {
        using var temp = TestDirectory.Create();
        var encoder = StagedEncoder(temp.Path, ExportEncoderKind.Cwebp);
        using var image = SolidImage(16, 12);
        WebPMetadataTests.AddMetadata(image);
        // What cwebp writes on Windows: the picture with no EXIF or XMP.
        ExportEncoderProcessRunner bareWebP = (_, arguments, _) =>
        {
            using var bare = SolidImage(16, 12);
            File.WriteAllBytes(arguments.SkipWhile(argument => argument != "-o").ElementAt(1), bare.ToByteArray(MagickFormat.WebP));
            return Completed();
        };

        var kept = ExportEncoderService.Encode(image, encoder, ExportEncoderSettings.Default, 82, bareWebP);
        ImageExportService.StripPhotoMetadata(image);
        var stripped = ExportEncoderService.Encode(image, encoder, ExportEncoderSettings.Default, 82, bareWebP);

        using var withMetadata = new MagickImage(kept);
        using var without = new MagickImage(stripped);
        Assert.Equal("Images test camera", withMetadata.GetExifProfile()?.GetValue(ExifTag.Make)?.Value);
        Assert.NotNull(withMetadata.GetXmpProfile());
        Assert.Null(without.GetExifProfile());
        Assert.Null(without.GetXmpProfile());
    }

    [Fact]
    public void Encode_WhenTheEncoderFails_ReportsTheExitCodeAndItsFirstErrorLine()
    {
        using var temp = TestDirectory.Create();
        var encoder = StagedEncoder(temp.Path, ExportEncoderKind.Avifenc);

        using var image = SolidImage(3, 2);
        var error = Assert.Throws<InvalidOperationException>(() => ExportEncoderService.Encode(
            image, encoder, ExportEncoderSettings.Default, 72, (_, _, _) =>
                new BoundedProcessResult(BoundedProcessStatus.Completed, 1, "", "\r\nERROR: Failed to encode image\r\nmore")));

        Assert.Equal("avifenc exited with code 1: ERROR: Failed to encode image", error.Message);
    }

    [Fact]
    public void Encode_WhenTheVisualCppRuntimeIsMissing_NamesIt()
    {
        using var temp = TestDirectory.Create();
        var encoder = StagedEncoder(temp.Path, ExportEncoderKind.Avifenc);

        using var image = SolidImage(3, 2);
        var error = Assert.Throws<InvalidOperationException>(() => ExportEncoderService.Encode(
            image, encoder, ExportEncoderSettings.Default, 72, (_, _, _) =>
                new BoundedProcessResult(BoundedProcessStatus.Completed, DllNotFound, "", "")));

        Assert.Equal(
            "avifenc could not start because the Microsoft Visual C++ 2015-2022 runtime (vcruntime140.dll) is not installed.",
            error.Message);
    }

    [Fact]
    public void Encode_WhenAnEncoderWithNoRuntimeMissesALibrary_SaysSo()
    {
        using var temp = TestDirectory.Create();
        var encoder = StagedEncoder(temp.Path, ExportEncoderKind.Cjxl);

        using var image = SolidImage(3, 2);
        var error = Assert.Throws<InvalidOperationException>(() => ExportEncoderService.Encode(
            image, encoder, ExportEncoderSettings.Default, 90, (_, _, _) =>
                new BoundedProcessResult(BoundedProcessStatus.Completed, DllNotFound, "", "")));

        Assert.Equal("cjxl could not start because a library it needs is missing (exit code 0xC0000135).", error.Message);
    }

    [Fact]
    public void Encode_WhenTheOutputIsNotTheChosenFormat_Throws()
    {
        using var temp = TestDirectory.Create();
        var encoder = StagedEncoder(temp.Path, ExportEncoderKind.Cjxl);

        using var image = SolidImage(3, 2);
        var error = Assert.Throws<InvalidOperationException>(() => ExportEncoderService.Encode(
            image, encoder, ExportEncoderSettings.Default, 90, (_, arguments, _) =>
            {
                File.WriteAllBytes(arguments[1], PngBytes(3, 2));
                return Completed();
            }));

        Assert.Equal("cjxl did not write a JPEG XL file.", error.Message);
    }

    [Fact]
    public void Encode_WhenTheExecutableChangedSinceItWasChecked_DoesNotRunIt()
    {
        using var temp = TestDirectory.Create();
        var encoder = StagedEncoder(temp.Path, ExportEncoderKind.Oxipng);
        File.WriteAllText(encoder.ExecutablePath!, "swapped after the check");
        var ran = false;

        using var image = SolidImage(3, 2);
        Assert.Throws<InvalidOperationException>(() => ExportEncoderService.Encode(
            image, encoder, ExportEncoderSettings.Default, 92, (_, _, _) =>
            {
                ran = true;
                return Completed();
            }));

        Assert.False(ran);
    }

    [Fact]
    public void RunProcess_StopsAHungEncoderAtTheTimeLimit()
    {
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var timer = Stopwatch.StartNew();

        var result = ExportEncoderService.RunProcess(powershell, ["-NoProfile", "-Command", "Start-Sleep -Seconds 30"], 500);

        Assert.Equal(BoundedProcessStatus.TimedOut, result.Status);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(20), $"took {timer.Elapsed}");
    }

    [Fact]
    public void RunProcess_StartsTheEncoderInsideAJobThatAllowsNoSecondProcess()
    {
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");

        var result = ExportEncoderService.RunProcess(cmd, ["/c", "cmd.exe /c echo inner-ran"], 10_000);

        Assert.Equal(BoundedProcessStatus.Completed, result.Status);
        Assert.DoesNotContain("inner-ran", result.StandardOutput, StringComparison.Ordinal);
    }

    internal static ExportEncoderStatus StagedEncoder(string baseDirectory, ExportEncoderKind kind)
    {
        var real = ExportEncoderRuntime.Pins.First(pin => pin.Kind == kind);
        var exe = ExportEncoderRuntimeTests.StageFake(baseDirectory, real.Executable, "fake " + real.Name);
        var pin = real with { ExecutableSha256 = ExportEncoderRuntimeTests.Sha256Of(exe) };
        return new ExportEncoderStatus(pin, exe, ExportEncoderHashState.Matches, pin.ExecutableSha256, null);
    }

    internal static ExportEncoderStatus MissingEncoder(ExportEncoderKind kind)
        => new(ExportEncoderRuntime.Pins.First(pin => pin.Kind == kind), null, ExportEncoderHashState.NotStaged, null, null);

    internal static BoundedProcessResult Completed() => new(BoundedProcessStatus.Completed, 0, "", "");

    // Raw pixels: the app's policy blocks pseudo-coders such as "xc:".
    internal static MagickImage SolidImage(uint width, uint height, byte red = 0x20, byte green = 0x90, byte blue = 0x90)
    {
        var pixels = new byte[width * height * 3];
        for (var index = 0; index < pixels.Length; index += 3)
        {
            pixels[index] = red;
            pixels[index + 1] = green;
            pixels[index + 2] = blue;
        }

        return new MagickImage(pixels, new PixelReadSettings(width, height, StorageType.Char, PixelMapping.RGB));
    }

    internal static byte[] PngBytes(uint width, uint height)
    {
        using var image = SolidImage(width, height, 0xF0, 0x80, 0x10);
        return image.ToByteArray(MagickFormat.Png);
    }
}
