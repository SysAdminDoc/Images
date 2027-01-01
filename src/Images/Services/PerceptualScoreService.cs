using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using ImageMagick;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// SSIMULACRA2 (100 is identical, about 90 is visually lossless, below 50 is poor) and the
/// Butteraugli distance (0 is identical, under about 1 is hard to see). Null when a tool failed.
/// </summary>
public sealed record PerceptualScores(double? Ssimulacra2, double? Butteraugli, bool Cropped);

/// <summary>
/// The reference and the encoded picture as 8-bit PPM files, flattened on white and cropped
/// alike; Dispose deletes them. Both pictures must be <see cref="Width"/> by <see cref="Height"/>.
/// </summary>
public sealed class PerceptualScorePair : IDisposable
{
    private readonly MagickGeometry? _crop;

    internal PerceptualScorePair(string folder, uint width, uint height, MagickGeometry? crop)
    {
        Folder = folder;
        Width = width;
        Height = height;
        _crop = crop;
    }

    public string Folder { get; }
    public uint Width { get; }
    public uint Height { get; }
    public string ReferencePath => Path.Combine(Folder, "reference.ppm");
    public string EncodedPath => Path.Combine(Folder, "encoded.ppm");
    public bool Cropped => _crop is not null;
    public bool IsComplete => File.Exists(ReferencePath) && File.Exists(EncodedPath);

    internal void WriteReference(IMagickImage<float> image) => Write(image, ReferencePath);

    internal void WriteEncoded(IMagickImage<float> image) => Write(image, EncodedPath);

    private void Write(IMagickImage<float> image, string path)
    {
        if (image.Width != Width || image.Height != Height)
            throw new ArgumentException(Strings.PerceptualScoreSizeMismatch);

        using var copy = image.Clone();
        if (_crop is not null)
        {
            copy.Crop(_crop);
            copy.ResetPage();
        }
        if (copy.HasAlpha)
        {
            copy.BackgroundColor = MagickColors.White;
            copy.Alpha(AlphaAction.Remove);
        }
        copy.ColorSpace = ColorSpace.sRGB;
        copy.Depth = 8;
        copy.Write(path, MagickFormat.Ppm);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Folder))
                Directory.Delete(Folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A tool still closing its handle; the next prune takes the folder.
        }
    }
}

/// <summary>
/// V50-23: scores an export preview against the picture it was made from with libjxl's
/// ssimulacra2 and butteraugli_main, staged beside the encoders and checked against their pins.
/// Both run at once in capped child processes. A picture over <see cref="MaxScoredPixels"/> is
/// scored on a centered <see cref="CropSide"/> square at full resolution, which keeps a 12 MP
/// photo under 2 s while still judging artifacts at their real size.
/// </summary>
public static class PerceptualScoreService
{
    public const string Ssimulacra2Name = "ssimulacra2";
    public const string ButteraugliName = "butteraugli_main";
    public const long MaxScoredPixels = 4_200_000;
    public const int CropSide = 2048;

    private const long MemoryLimitBytes = 1536L * 1024 * 1024;
    private const int TimeoutMilliseconds = 30_000;
    private const int OutputLimitBytes = 64 * 1024;
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(PerceptualScoreService));

    public static bool IsAvailable(string? baseDirectory = null)
        => ExportEncoderRuntime.FindPinnedMetric(Ssimulacra2Name, baseDirectory) is not null &&
           ExportEncoderRuntime.FindPinnedMetric(ButteraugliName, baseDirectory) is not null;

    /// <summary>
    /// Starts a pair for pictures of this size: over <see cref="MaxScoredPixels"/>, both are
    /// cropped to the same centered <see cref="CropSide"/> square.
    /// </summary>
    internal static PerceptualScorePair StartPair(uint width, uint height)
    {
        var crop = (long)width * height > MaxScoredPixels
            ? new MagickGeometry(
                (int)(width - Math.Min(width, CropSide)) / 2,
                (int)(height - Math.Min(height, CropSide)) / 2,
                Math.Min(width, CropSide),
                Math.Min(height, CropSide))
            : null;

        var folder = Path.Combine(Path.GetTempPath(), "Images-scores", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return new PerceptualScorePair(folder, width, height, crop);
    }

    /// <summary>Runs both tools on the pair at once; cancelling ends them.</summary>
    public static PerceptualScores Score(PerceptualScorePair pair, CancellationToken cancellationToken, string? baseDirectory = null)
    {
        var ssimulacra2 = ExportEncoderRuntime.FindPinnedMetric(Ssimulacra2Name, baseDirectory);
        var butteraugli = ExportEncoderRuntime.FindPinnedMetric(ButteraugliName, baseDirectory);
        var ssimTask = Task.Run(() => ssimulacra2 is null ? null : ParseSsimulacra2(RunTool(ssimulacra2, pair, cancellationToken)), cancellationToken);
        var butterTask = Task.Run(() => butteraugli is null ? null : ParseButteraugli(RunTool(butteraugli, pair, cancellationToken)), cancellationToken);
        Task.WaitAll([ssimTask, butterTask], cancellationToken);
        return new PerceptualScores(ssimTask.Result, butterTask.Result, pair.Cropped);
    }

    /// <summary>V50-22: only the SSIMULACRA2 score, for best-of export. Null when the tool isn't staged or fails.</summary>
    internal static double? ScoreSsimulacra2(PerceptualScorePair pair, CancellationToken cancellationToken, string? baseDirectory = null)
        => ExportEncoderRuntime.FindPinnedMetric(Ssimulacra2Name, baseDirectory) is { } tool
            ? ParseSsimulacra2(RunTool(tool, pair, cancellationToken))
            : null;

    private static string? RunTool(string executable, PerceptualScorePair pair, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = pair.Folder,
        };
        start.ArgumentList.Add(pair.ReferencePath);
        start.ArgumentList.Add(pair.EncodedPath);

        CancellationTokenRegistration registration = default;
        using var job = ChildProcessJob.Create(MemoryLimitBytes, OfflineSandbox.Scores);
        try
        {
            // Offline, in the scorers' own AppContainer: the tool reads its own folder and the pair's, nothing else.
            OfflineSandbox.Scores.Allow(Path.GetDirectoryName(executable)!, FileSystemRights.ReadAndExecute);
            OfflineSandbox.Scores.Allow(pair.Folder, FileSystemRights.Read);
            var result = BoundedProcessRunner.Run(
                start,
                TimeoutMilliseconds,
                OutputLimitBytes,
                OutputLimitBytes,
                started: process => registration = cancellationToken.Register(() => EndProcess(process)),
                job: job);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Status != BoundedProcessStatus.Completed || result.ExitCode != 0)
            {
                Log.LogWarning("{Tool} ended with {Status} {ExitCode}: {Error}", Path.GetFileName(executable), result.Status, result.ExitCode, result.StandardError.Trim());
                return null;
            }
            return result.StandardOutput;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            Log.LogWarning(ex, "{Tool} could not start offline", Path.GetFileName(executable));
            return null;
        }
        finally
        {
            registration.Dispose();
        }
    }

    private static void EndProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It ended on its own in the meantime.
        }
    }

    /// <summary>ssimulacra2 prints one number.</summary>
    internal static double? ParseSsimulacra2(string? output)
        => FirstNumber(output);

    /// <summary>butteraugli_main prints the max-norm distance, then a "3-norm: x" line.</summary>
    internal static double? ParseButteraugli(string? output)
        => FirstNumber(output);

    private static double? FirstNumber(string? output)
    {
        foreach (var line in (output ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (double.TryParse(line, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value))
                return value;
        }
        return null;
    }
}
