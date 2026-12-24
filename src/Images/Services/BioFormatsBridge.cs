using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public enum BioFormatsToolsState
{
    NotSet,
    JarMissing,
    JavaMissing,
    Ready,
}

/// <summary>
/// Opens microscopy formats only Bio-Formats reads (Zeiss CZI, Leica LIF, Nikon ND2, Olympus OIB
/// and others) through a bftools folder and a Java runtime the user picks in Settings. Bio-Formats
/// is Java and GPL, so it never runs inside the viewer and never ships with it: each file is
/// converted once, in a child process under a time and memory limit, to an OME-TIFF in the app's
/// cache that then opens through the normal TIFF path. Nothing is looked up on PATH and nothing
/// is downloaded.
/// </summary>
public static class BioFormatsBridge
{
    /// <summary>
    /// Formats only Bio-Formats reads, listed in folders whether or not the tools are set so opening
    /// one says what's missing. DeltaVision .dv and .r3d stay out: those names also belong to DV
    /// video and RED camera footage.
    /// </summary>
    public static readonly string[] Extensions =
    [
        ".czi", ".lif", ".nd2", ".oib", ".oif", ".ims", ".zvi", ".lei", ".lsm", ".vsi"
    ];

    private const string JarName = "bioformats_package.jar";
    private const string ConverterClass = "loci.formats.tools.ImageConverter";
    private const int HeapMegabytes = 1536;
    private const long MemoryLimitBytes = 2L * 1024 * 1024 * 1024;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromDays(7);
    private static readonly HashSet<string> ExtensionSet = new(Extensions, StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim ConvertGate = new(1, 1);
    private static readonly ILogger LogSink = Log.Get("Images.BioFormats");
    private static volatile string? _toolsFolder;
    private static volatile string? _javaPath;

    /// <summary>How long one conversion may run before it is stopped.</summary>
    internal static TimeSpan ConversionLimit { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>Where converted OME-TIFFs are kept, keyed by the source's path, size and time.</summary>
    internal static string CacheDirectory { get; set; } =
        AppStorage.TryGetAppDirectory("bioformats") ?? Path.Combine(Path.GetTempPath(), "Images", "bioformats");

    /// <summary>Applies the two Settings paths and lists the microscopy extensions in folders.</summary>
    public static void Configure(string? toolsFolder, string? javaPath)
    {
        _toolsFolder = Clean(toolsFolder);
        _javaPath = Clean(javaPath);
        DirectoryNavigator.IncludeExtensions(Extensions, include: true);
    }

    public static bool IsBioFormatsExtension(string extension) => ExtensionSet.Contains(extension);

    public static BioFormatsToolsState State => Inspect(_toolsFolder, _javaPath);

    public static BioFormatsToolsState Inspect(string? toolsFolder, string? javaPath)
    {
        toolsFolder = Clean(toolsFolder);
        javaPath = Clean(javaPath);
        if (toolsFolder is null && javaPath is null)
            return BioFormatsToolsState.NotSet;
        if (FindJar(toolsFolder) is null)
            return BioFormatsToolsState.JarMissing;
        return ResolveJava(javaPath) is null ? BioFormatsToolsState.JavaMissing : BioFormatsToolsState.Ready;
    }

    /// <summary>The jar at the top of the bftools folder (the zip's layout) or in its bin folder (conda's).</summary>
    internal static string? FindJar(string? toolsFolder)
    {
        if (toolsFolder is null || !Path.IsPathFullyQualified(toolsFolder))
            return null;

        return new[] { Path.Combine(toolsFolder, JarName), Path.Combine(toolsFolder, "bin", JarName) }
            .FirstOrDefault(File.Exists);
    }

    /// <summary>java.exe itself, or the java.exe under a Java folder or its bin folder.</summary>
    internal static string? ResolveJava(string? javaPath)
    {
        if (javaPath is null || !Path.IsPathFullyQualified(javaPath))
            return null;
        if (File.Exists(javaPath))
            return Path.GetFileName(javaPath).Equals("java.exe", StringComparison.OrdinalIgnoreCase) ? javaPath : null;

        return new[] { Path.Combine(javaPath, "bin", "java.exe"), Path.Combine(javaPath, "java.exe") }
            .FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// The OME-TIFF for the file, converting it the first time. Throws with a status-bar message
    /// when the tools aren't set, the conversion fails, or it runs past <see cref="ConversionLimit"/>.
    /// </summary>
    public static string ConvertToOmeTiff(string sourcePath)
    {
        var name = Path.GetFileName(sourcePath);
        var jar = FindJar(_toolsFolder);
        var java = ResolveJava(_javaPath);
        if (jar is null || java is null)
            throw new InvalidOperationException(Strings.Format(nameof(Strings.BioFormatsNeedsToolsFormat), name));

        var target = CachePath(sourcePath);
        if (File.Exists(target))
            return target;

        ConvertGate.Wait();
        try
        {
            if (File.Exists(target))
                return target;

            Directory.CreateDirectory(CacheDirectory);
            PruneCache();
            // The writer is picked by extension, so the unfinished file ends in .ome.tif too.
            var partial = Path.Combine(CacheDirectory, $"{Path.GetFileNameWithoutExtension(target)}-{Guid.NewGuid():N}.ome.tif");
            var stopwatch = Stopwatch.StartNew();
            var result = RunConversion(BuildStart(java, jar, sourcePath, partial), ConversionLimit);
            if (result.Status != BoundedProcessStatus.Completed || result.ExitCode != 0 || !File.Exists(partial))
            {
                TryDelete(partial);
                LogSink.LogWarning("Bio-Formats could not convert {File}: {Status} exit {Exit}: {Error}", name, result.Status, result.ExitCode, LastLine(result));
                if (result.TimedOut)
                    throw new TimeoutException(Strings.Format(nameof(Strings.BioFormatsTimedOutFormat), name, (int)ConversionLimit.TotalSeconds));
                throw new InvalidOperationException(Strings.Format(nameof(Strings.BioFormatsFailedFormat), name, LastLine(result)));
            }

            File.Move(partial, target, overwrite: true);
            LogSink.LogInformation("Converted {File} with Bio-Formats in {Milliseconds} ms", name, stopwatch.ElapsedMilliseconds);
            return target;
        }
        finally
        {
            ConvertGate.Release();
        }
    }

    /// <summary>The OME-TIFF already made for the file, or null; never starts a conversion.</summary>
    public static string? CachedOmeTiff(string sourcePath)
    {
        try
        {
            var target = CachePath(sourcePath);
            return File.Exists(target) ? target : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string CachePath(string sourcePath)
        => Path.Combine(CacheDirectory, CacheKey(new FileInfo(sourcePath)) + ".ome.tif");

    internal static ProcessStartInfo BuildStart(string java, string jar, string sourcePath, string outputPath)
    {
        var start = new ProcessStartInfo(java)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[]
                 {
                     $"-Xmx{HeapMegabytes}m", "-Djava.awt.headless=true", "-cp", jar, ConverterClass,
                     "-no-upgrade", "-overwrite", sourcePath, outputPath,
                 })
        {
            start.ArgumentList.Add(argument);
        }

        return start;
    }

    /// <summary>Runs one conversion inside a job with a memory cap, stopping its whole tree at the limit.</summary>
    internal static BoundedProcessResult RunConversion(ProcessStartInfo start, TimeSpan limit)
    {
        using var job = ChildProcessJob.Create(MemoryLimitBytes);
        return BoundedProcessRunner.Run(
            start,
            (int)limit.TotalMilliseconds,
            BoundedProcessRunner.OperationOutputLimitBytes,
            BoundedProcessRunner.OperationOutputLimitBytes,
            job: job);
    }

    private static string CacheKey(FileInfo source)
    {
        var identity = $"{source.FullName.ToUpperInvariant()}|{source.Length}|{source.LastWriteTimeUtc.Ticks}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24].ToLowerInvariant();
    }

    private static void PruneCache()
    {
        try
        {
            foreach (var file in new DirectoryInfo(CacheDirectory).EnumerateFiles("*.ome.tif"))
            {
                if (DateTime.UtcNow - file.LastWriteTimeUtc > CacheLifetime)
                    TryDelete(file.FullName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSink.LogDebug(ex, "Could not prune the Bio-Formats cache");
        }
    }

    private static string LastLine(BoundedProcessResult result)
    {
        var text = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault()
            ?? result.Status.ToString();
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSink.LogDebug(ex, "Could not delete {Path}", path);
        }
    }

    private static string? Clean(string? path)
        => string.IsNullOrWhiteSpace(path) ? null : path.Trim().Trim('"');
}
