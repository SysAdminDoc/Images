using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public enum BioFormatsToolsState
{
    NotSet,
    JarMissing,
    /// <summary>The jar is older than <see cref="BioFormatsBridge.MinimumVersion"/>, or says no version.</summary>
    JarTooOld,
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
    private const string CacheSuffix = ".ome.tif";
    private const string ConverterClass = "loci.formats.tools.ImageConverter";
    private const int HeapMegabytes = 1536;
    private const long MemoryLimitBytes = 2L * 1024 * 1024 * 1024;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromDays(7);
    private static readonly HashSet<string> ExtensionSet = new(Extensions, StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim ConvertGate = new(1, 1);
    private static readonly ILogger LogSink = Log.Get("Images.BioFormats");
    private static volatile string? _toolsFolder;
    private static volatile string? _javaPath;
    private static readonly object JarVersionGate = new();
    private static (string Path, long Length, DateTime WrittenUtc, Version? Version)? _jarVersionCache;

    /// <summary>
    /// Bio-Formats up to 8.4.0 resolves XML external entities while it reads metadata
    /// (CVE-2026-22186, GHSA-x9vc-qh97-8gjp), so a file could make it read local files or reach
    /// the network. 8.5.0 fixed it.
    /// </summary>
    public static readonly Version MinimumVersion = new(8, 5, 0);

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
        var jar = FindJar(toolsFolder);
        if (jar is null)
            return BioFormatsToolsState.JarMissing;
        if (!IsSafeVersion(ReadJarVersion(jar)))
            return BioFormatsToolsState.JarTooOld;
        return ResolveJava(javaPath) is null ? BioFormatsToolsState.JavaMissing : BioFormatsToolsState.Ready;
    }

    /// <summary>The version of the jar in the bftools folder set in Settings, or null.</summary>
    public static Version? JarVersion => FindJar(_toolsFolder) is { } jar ? ReadJarVersion(jar) : null;

    private static bool IsSafeVersion(Version? version) => version is not null && version >= MinimumVersion;

    /// <summary>
    /// The Implementation-Version line of the jar's manifest ("8.0.0", "9.0.0"), or null when the
    /// jar can't be read or doesn't say. Kept until the file changes, since Settings asks often.
    /// </summary>
    internal static Version? ReadJarVersion(string jar)
    {
        try
        {
            var info = new FileInfo(jar);
            lock (JarVersionGate)
            {
                if (_jarVersionCache is { } cached && cached.Path == info.FullName && cached.Length == info.Length && cached.WrittenUtc == info.LastWriteTimeUtc)
                    return cached.Version;
            }

            Version? version = null;
            using (var archive = ZipFile.OpenRead(jar))
            {
                var manifest = archive.GetEntry("META-INF/MANIFEST.MF");
                if (manifest is not null && manifest.Length < 1024 * 1024)
                {
                    using var reader = new StreamReader(manifest.Open());
                    while (reader.ReadLine() is { } line)
                    {
                        if (!line.StartsWith("Implementation-Version:", StringComparison.OrdinalIgnoreCase))
                            continue;
                        // "9.1.0-SNAPSHOT" still compares as 9.1.0.
                        var text = line["Implementation-Version:".Length..].Trim().Split('-', '+')[0];
                        version = Version.TryParse(text, out var parsed) ? parsed : null;
                        break;
                    }
                }
            }

            lock (JarVersionGate)
                _jarVersionCache = (info.FullName, info.Length, info.LastWriteTimeUtc, version);
            return version;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            LogSink.LogWarning(ex, "Could not read the Bio-Formats version from {Jar}", jar);
            return null;
        }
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
        if (!IsSafeVersion(ReadJarVersion(jar)))
            throw new InvalidOperationException(Strings.Format(nameof(Strings.BioFormatsTooOldFormat), name));

        var target = CachePath(sourcePath);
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
            var result = RunConversion(BuildStart(java, jar, sourcePath, partial), ConversionLimit);
            if (result.Status != BoundedProcessStatus.Completed || result.ExitCode != 0 || !File.Exists(partial))
            {
                ConvertedFileCache.TryDelete(partial, LogSink);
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
        => ConvertedFileCache.PathFor(CacheDirectory, sourcePath, CacheSuffix);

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

    private static string LastLine(BoundedProcessResult result)
    {
        var text = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault()
            ?? result.Status.ToString();
    }

    private static string? Clean(string? path)
        => string.IsNullOrWhiteSpace(path) ? null : path.Trim().Trim('"');
}
