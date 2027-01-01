using System.Diagnostics;
using System.Globalization;
using System.IO;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

public enum AvifChromaSubsampling
{
    Yuv420,
    Yuv444,
}

/// <summary>
/// The per-format controls of the bundled encoders. Quality comes from the export quality slider;
/// only the fields of the encoder that runs are used.
/// </summary>
public sealed record ExportEncoderSettings(
    int PngOptimizationLevel = 2,
    bool WebPLossless = false,
    int WebPEffort = 4,
    bool AvifLossless = false,
    int AvifSpeed = 6,
    AvifChromaSubsampling AvifChroma = AvifChromaSubsampling.Yuv420,
    bool JxlLossless = false,
    int JxlEffort = 7)
{
    public static ExportEncoderSettings Default { get; } = new();

    public ExportEncoderSettings Normalize() => this with
    {
        PngOptimizationLevel = Math.Clamp(PngOptimizationLevel, 0, 6),
        WebPEffort = Math.Clamp(WebPEffort, 0, 6),
        AvifSpeed = Math.Clamp(AvifSpeed, 0, 10),
        JxlEffort = Math.Clamp(JxlEffort, 1, 10),
    };
}

internal delegate BoundedProcessResult ExportEncoderProcessRunner(
    string executablePath,
    IReadOnlyList<string> arguments,
    int timeoutMilliseconds);

/// <summary>
/// Runs one staged, hash-checked encoder on a PNG that Magick.NET wrote. The encoder works in a
/// private temporary folder; the caller gets the finished bytes only after the tool exited cleanly
/// and wrote a file of the right format, so a failed or killed run never reaches the destination.
/// </summary>
internal static class ExportEncoderService
{
    internal const int EncodeTimeoutMilliseconds = 120_000;

    // avifenc and cjxl hold several copies of a large picture while they search for the smallest file.
    private const long EncoderMemoryLimitBytes = 4L * 1024 * 1024 * 1024;

    private const int StatusDllNotFound = unchecked((int)0xC0000135);

    internal static IReadOnlyList<string> BuildArguments(
        ExportEncoderKind kind,
        ExportEncoderSettings settings,
        int quality,
        string inputPath,
        string outputPath)
    {
        // cjxl takes its files before the options, so a path must never look like one.
        if (!Path.IsPathFullyQualified(inputPath) || !Path.IsPathFullyQualified(outputPath))
            throw new ArgumentException(Strings.ExportEncoderAbsolutePathsRequired);

        settings = settings.Normalize();
        var q = Text(Math.Clamp(quality, 1, 100));
        return kind switch
        {
            ExportEncoderKind.Oxipng =>
                ["-o", Text(settings.PngOptimizationLevel), "--quiet", "--out", outputPath, "--", inputPath],
            // cwebp drops every profile unless asked; Magick.NET writes the source ICC profile into input.png.
            ExportEncoderKind.Cwebp when settings.WebPLossless =>
                ["-lossless", "-q", q, "-m", Text(settings.WebPEffort), "-mt", "-metadata", "icc", "-quiet", "-o", outputPath, "--", inputPath],
            ExportEncoderKind.Cwebp =>
                ["-q", q, "-m", Text(settings.WebPEffort), "-mt", "-metadata", "icc", "-quiet", "-o", outputPath, "--", inputPath],
            // Lossless sets 4:4:4 and quality 100 itself.
            ExportEncoderKind.Avifenc when settings.AvifLossless =>
                ["-l", "-s", Text(settings.AvifSpeed), "-o", outputPath, "--", inputPath],
            ExportEncoderKind.Avifenc =>
                ["-q", q, "-s", Text(settings.AvifSpeed), "-y", settings.AvifChroma == AvifChromaSubsampling.Yuv444 ? "444" : "420", "-o", outputPath, "--", inputPath],
            ExportEncoderKind.Cjxl when settings.JxlLossless =>
                [inputPath, outputPath, "-d", "0", "-e", Text(settings.JxlEffort), "--quiet"],
            ExportEncoderKind.Cjxl =>
                [inputPath, outputPath, "-q", q, "-e", Text(settings.JxlEffort), "--quiet"],
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    /// <summary>Encodes <paramref name="image"/> with the staged encoder and returns the file bytes.</summary>
    internal static byte[] Encode(
        IMagickImage<float> image,
        ExportEncoderStatus encoder,
        ExportEncoderSettings settings,
        int quality,
        ExportEncoderProcessRunner? runner = null,
        int timeoutMilliseconds = EncodeTimeoutMilliseconds)
    {
        if (!encoder.Available || encoder.ExecutablePath is null)
            throw new InvalidOperationException(Strings.Format(nameof(Strings.ExportEncoderNotPinnedFormat), encoder.Pin.Name));

        var name = encoder.Pin.Name;
        var work = Path.Combine(Path.GetTempPath(), "Images", "encode-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var input = Path.Combine(work, "input.png");
            var output = Path.Combine(work, "output" + encoder.Pin.Extension);
            using (var stream = new FileStream(input, FileMode.CreateNew, FileAccess.Write))
                image.Write(stream, MagickFormat.Png);

            // Hold the executable open for reading only, so it cannot be swapped between this
            // check and the end of the run.
            using var executable = new FileStream(encoder.ExecutablePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!string.Equals(ExportEncoderRuntime.GetSha256(executable), encoder.Pin.ExecutableSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(Strings.Format(nameof(Strings.ExportEncoderChangedOnDiskFormat), name, encoder.Pin.Version));

            var arguments = BuildArguments(encoder.Pin.Kind, settings, quality, input, output);
            BoundedProcessResult result;
            try
            {
                result = (runner ?? RunProcess)(encoder.ExecutablePath, arguments, timeoutMilliseconds);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                throw new InvalidOperationException(Strings.Format(nameof(Strings.ExportEncoderStartFailedDetailsFormat), name, ex.Message), ex);
            }

            if (result.TimedOut)
                throw new InvalidOperationException(Strings.FormatPlural("ExportEncoderTimedOutFormat", timeoutMilliseconds / 1000, name, timeoutMilliseconds / 1000));
            if (result.OutputLimitExceeded)
                throw new InvalidOperationException(Strings.Format(nameof(Strings.ExportEncoderOutputLimitFormat), name));
            if (result.Status == BoundedProcessStatus.StartFailed)
                throw new InvalidOperationException(Strings.Format(nameof(Strings.ExportEncoderStartFailedFormat), name));
            // Windows ends a process whose DLLs it cannot find before the encoder prints anything.
            if (result.ExitCode == StatusDllNotFound)
            {
                throw new InvalidOperationException(encoder.Pin.Needs is { Length: > 0 } needs
                    ? Strings.Format(nameof(Strings.ExportEncoderDependencyMissingFormat), name, needs)
                    : Strings.Format(nameof(Strings.ExportEncoderLibraryMissingFormat), name));
            }
            if (result.ExitCode != 0)
            {
                var detail = FirstLine(result.StandardError, result.StandardOutput);
                throw new InvalidOperationException(detail is null
                    ? Strings.Format(nameof(Strings.RepackToolFailedFormat), name, result.ExitCode)
                    : Strings.Format(nameof(Strings.ExportEncoderExitCodeDetailsFormat), name, result.ExitCode, detail));
            }

            var bytes = File.Exists(output) ? File.ReadAllBytes(output) : [];
            if (!HasSignature(encoder.Pin.Kind, bytes))
                throw new InvalidOperationException(Strings.Format(nameof(Strings.ExportEncoderInvalidOutputFormat), name, encoder.Pin.Format));

            // cwebp reads its input through WIC and never sees EXIF or XMP, so they are put back here.
            // A caller that strips metadata has already taken them off the image.
            if (encoder.Pin.Kind == ExportEncoderKind.Cwebp)
                bytes = WebPMetadata.Add(bytes, image.GetProfile("exif")?.ToByteArray(), image.GetProfile("xmp")?.ToByteArray());
            return bytes;
        }
        finally
        {
            TryDeleteDirectory(work);
        }
    }

    internal static BoundedProcessResult RunProcess(
        string executablePath,
        IReadOnlyList<string> arguments,
        int timeoutMilliseconds)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = Path.GetDirectoryName(executablePath) ?? "",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);

        // In a job of its own: one process, a memory cap, and gone if Images exits.
        using var job = ChildProcessJob.Create(EncoderMemoryLimitBytes);
        return BoundedProcessRunner.Run(
            psi,
            timeoutMilliseconds,
            BoundedProcessRunner.OperationOutputLimitBytes,
            BoundedProcessRunner.OperationOutputLimitBytes,
            job: job);
    }

    internal static bool HasSignature(ExportEncoderKind kind, ReadOnlySpan<byte> bytes)
        => kind switch
        {
            ExportEncoderKind.Oxipng => bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
            ExportEncoderKind.Cwebp => bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8),
            ExportEncoderKind.Avifenc => bytes.Length >= 12 && bytes[4..8].SequenceEqual("ftyp"u8),
            ExportEncoderKind.Cjxl => bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0x0A]) ||
                                      bytes.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0x00, 0x0C, 0x4A, 0x58, 0x4C, 0x20, 0x0D, 0x0A, 0x87, 0x0A]),
            _ => false,
        };

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string? FirstLine(params string[] texts)
        => texts
            .SelectMany(text => (text ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            .Select(line => line.Trim())
            .FirstOrDefault(line => line.Length > 0);

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A killed encoder can hold its output for a moment; leftovers sit under %TEMP%\Images.
        }
    }
}
