using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>What idiff found comparing two pictures.</summary>
public sealed record OiioDifference(bool Passed, bool Warned, double MaxError, string? MaxErrorAt, int ExitCode, string Output);

/// <summary>
/// OpenImageIO's oiiotool and idiff as an optional sidecar, staged by
/// <c>scripts/Prepare-OiioBundle.ps1</c> under <c>Codecs\OpenImageIO</c>. With the setting on,
/// DPX, Cineon and multi-part or deep EXR files are converted once, in a job-capped child process,
/// to a 16-bit TIFF (one page per part) that opens through the normal TIFF path. Without the
/// bundle or the setting, nothing here runs.
/// </summary>
public static partial class OiioToolRuntime
{
    public const string EnvironmentVariable = "IMAGES_OIIO_DIR";

    private const long MemoryLimitBytes = 2L * 1024 * 1024 * 1024;
    private const string CacheSuffix = ".tif";
    private const int InfoTimeoutMilliseconds = 10_000;
    private const int InfoOutputLimitBytes = 256 * 1024;
    private const int ExrMultipartFlag = 0x1000;
    private const int ExrDeepFlag = 0x800;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromDays(7);
    private static readonly SemaphoreSlim ConvertGate = new(1, 1);
    private static readonly ILogger LogSink = Log.Get("Images.OpenImageIO");
    private static volatile bool _enabled;

    /// <summary>Set from Settings > Advanced.</summary>
    public static bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    internal static string? DirectoryOverride { get; set; }

    internal static TimeSpan ConversionLimit { get; set; } = TimeSpan.FromMinutes(1);

    internal static string CacheDirectory { get; set; } =
        AppStorage.TryGetAppDirectory("oiio") ?? Path.Combine(Path.GetTempPath(), "Images", "oiio");

    public static string ToolDirectory
        => DirectoryOverride
           ?? (Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } fromEnvironment
               ? fromEnvironment.Trim().Trim('"')
               : Path.Combine(AppContext.BaseDirectory, "Codecs", "OpenImageIO"));

    public static string? OiioTool => Existing("oiiotool.exe");

    public static string? IDiff => Existing("idiff.exe");

    public static bool IsStaged => OiioTool is not null && IDiff is not null;

    /// <summary>The setting is on and the tools are staged.</summary>
    public static bool IsActive => Enabled && IsStaged;

    /// <summary>DPX and Cineon always; EXR only when it has several parts or deep samples, which Magick.NET can't show.</summary>
    public static bool Handles(string path)
    {
        var extension = Path.GetExtension(path);
        if (extension.Equals(".dpx", StringComparison.OrdinalIgnoreCase) || extension.Equals(".cin", StringComparison.OrdinalIgnoreCase))
            return true;
        return extension.Equals(".exr", StringComparison.OrdinalIgnoreCase) && (ExrFlags(path) & (ExrMultipartFlag | ExrDeepFlag)) != 0;
    }

    public static bool IsDpxOrCineon(string path)
        => Path.GetExtension(path) is { } extension &&
           (extension.Equals(".dpx", StringComparison.OrdinalIgnoreCase) || extension.Equals(".cin", StringComparison.OrdinalIgnoreCase));

    /// <summary>The version field's flag bits from an EXR header, or 0 when it isn't one.</summary>
    internal static int ExrFlags(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[8];
            if (stream.Read(header) < 8 || header[0] != 0x76 || header[1] != 0x2F || header[2] != 0x31 || header[3] != 0x01)
                return 0;
            return BitConverter.ToInt32(header[4..]) & ~0xFF;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>The 16-bit TIFF made from the file, converting it the first time.</summary>
    public static string ConvertForViewing(string sourcePath)
    {
        var name = Path.GetFileName(sourcePath);
        var tool = OiioTool ?? throw new InvalidOperationException(Strings.Format(nameof(Strings.OiioMissingFormat), name));
        var target = ConvertedFileCache.PathFor(CacheDirectory, sourcePath, CacheSuffix);
        if (File.Exists(target))
            return target;

        ConvertGate.Wait();
        try
        {
            if (File.Exists(target))
                return target;

            Directory.CreateDirectory(CacheDirectory);
            ConvertedFileCache.Prune(CacheDirectory, "*" + CacheSuffix, CacheLifetime, LogSink);
            var partial = ConvertedFileCache.PartialFor(target, CacheSuffix);
            var stopwatch = Stopwatch.StartNew();
            var result = Run(BuildConversion(tool, sourcePath, partial, ExrFlags(sourcePath)), ConversionLimit, BoundedProcessRunner.OperationOutputLimitBytes);
            if (result.Status != BoundedProcessStatus.Completed || result.ExitCode != 0 || !File.Exists(partial))
            {
                ConvertedFileCache.TryDelete(partial, LogSink);
                var reason = LastLine(result);
                LogSink.LogWarning("oiiotool could not convert {File}: {Status} exit {Exit}: {Error}", name, result.Status, result.ExitCode, reason);
                throw result.TimedOut
                    ? new TimeoutException(Strings.Format(nameof(Strings.OiioTimedOutFormat), name, (int)ConversionLimit.TotalSeconds))
                    : new InvalidOperationException(Strings.Format(nameof(Strings.OiioFailedFormat), name, reason));
            }

            File.Move(partial, target, overwrite: true);
            LogSink.LogInformation("Converted {File} with oiiotool in {Milliseconds} ms", name, stopwatch.ElapsedMilliseconds);
            return target;
        }
        finally
        {
            ConvertGate.Release();
        }
    }

    /// <summary>
    /// Every part becomes a page. EXR is scene-linear with no colour tag in most files, so it is
    /// read as linear Rec.709 and shown in sRGB, the way the viewer shows EXR already; DPX and
    /// Cineon keep their stored values.
    /// </summary>
    internal static ProcessStartInfo BuildConversion(string tool, string sourcePath, string outputPath, int exrFlags)
    {
        var arguments = new List<string> { "-a", sourcePath };
        if (Path.GetExtension(sourcePath).Equals(".exr", StringComparison.OrdinalIgnoreCase))
        {
            if ((exrFlags & ExrDeepFlag) != 0)
                arguments.Add("--flatten");
            arguments.AddRange(["--iscolorspace", "lin_rec709_scene", "--tocolorspace", "srgb_rec709_scene"]);
        }

        arguments.AddRange(["-d", "uint16", "-o", outputPath]);
        return Start(tool, arguments);
    }

    /// <summary>oiiotool's full header listing for the details panel, or null when it can't be read.</summary>
    public static string? ReadInfo(string sourcePath)
    {
        if (OiioTool is not { } tool)
            return null;

        var result = Run(Start(tool, ["--info", "-v", sourcePath]), TimeSpan.FromMilliseconds(InfoTimeoutMilliseconds), InfoOutputLimitBytes);
        return result.Status == BoundedProcessStatus.Completed && result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StandardOutput)
            ? result.StandardOutput.Replace("\r\n", "\n").Trim()
            : null;
    }

    /// <summary>idiff's verdict on two pictures with its default thresholds (any pixel off by more than 1e-6 fails).</summary>
    public static OiioDifference Compare(string first, string second)
    {
        var tool = IDiff ?? throw new InvalidOperationException(Strings.Format(nameof(Strings.OiioMissingFormat), Path.GetFileName(first)));
        var result = Run(Start(tool, [first, second]), ConversionLimit, InfoOutputLimitBytes);
        if (result.TimedOut)
            throw new TimeoutException(Strings.Format(nameof(Strings.OiioTimedOutFormat), Path.GetFileName(first), (int)ConversionLimit.TotalSeconds));

        return ParseDifference(result.ExitCode ?? -1, result.StandardOutput + "\n" + result.StandardError);
    }

    internal static OiioDifference ParseDifference(int exitCode, string output)
    {
        var match = MaxErrorPattern().Match(output);
        var maxError = match.Success && double.TryParse(match.Groups["value"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
        var at = match.Success && match.Groups["at"].Success ? match.Groups["at"].Value.Trim() : null;
        // idiff exits 0 for a match, 1 for a warning and 2 or more for a failure or an unreadable file.
        return new OiioDifference(exitCode == 0, exitCode == 1, maxError, at, exitCode, output.Trim());
    }

    [GeneratedRegex(@"Max error\s*=\s*(?<value>[-+0-9.eE]+)(?:\s*@\s*\((?<at>[^)]*)\))?")]
    private static partial Regex MaxErrorPattern();

    private static ProcessStartInfo Start(string tool, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(tool)!,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        return start;
    }

    private static BoundedProcessResult Run(ProcessStartInfo start, TimeSpan limit, int outputLimit)
    {
        using var job = ChildProcessJob.Create(MemoryLimitBytes);
        return BoundedProcessRunner.Run(start, (int)limit.TotalMilliseconds, outputLimit, outputLimit, job: job);
    }

    private static string? Existing(string fileName)
    {
        var path = Path.Combine(ToolDirectory, fileName);
        return Path.IsPathFullyQualified(path) && File.Exists(path) ? path : null;
    }

    private static string LastLine(BoundedProcessResult result)
    {
        var text = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                   .LastOrDefault(line => !line.StartsWith('>') && !line.StartsWith("Full command line", StringComparison.Ordinal))
               ?? result.Status.ToString();
    }
}
