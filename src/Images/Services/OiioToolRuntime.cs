using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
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
/// <para>
/// The tools run offline (V140-149), in the AppContainer plugins use: no network, and of the
/// user's files only a copy of the picture, put in a run folder that is deleted afterwards. EXR
/// stays with the built-in decoder until the staged OpenEXR is <see cref="MinimumOpenExr"/> or newer.
/// </para>
/// </summary>
public static partial class OiioToolRuntime
{
    public const string EnvironmentVariable = "IMAGES_OIIO_DIR";

    private const long MemoryLimitBytes = 2L * 1024 * 1024 * 1024;
    private const string CacheSuffix = ".tif";
    private const string RunPrefix = "run-";
    private const int InfoTimeoutMilliseconds = 10_000;
    private const int InfoOutputLimitBytes = 256 * 1024;
    private const int ExrMultipartFlag = 0x1000;
    private const int ExrDeepFlag = 0x800;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromDays(7);
    private static readonly TimeSpan RunFolderLifetime = TimeSpan.FromDays(1);
    private static readonly SemaphoreSlim ConvertGate = new(1, 1);
    private static readonly ILogger LogSink = Log.Get("Images.OpenImageIO");

    // Each file goes only to the reader its extension names, so a renamed file never reaches
    // another decoder in the bundle.
    private static readonly string[] OneReaderPerFile = ["--oiioattrib", "try_all_readers", "0"];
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

    /// <summary>
    /// The first OpenEXR with both fixes the tools need before they are handed an EXR:
    /// GHSA-frx8-5p4h-j8m7 (fixed in 3.5.3) and GHSA-hjw7-cqx6-rwq5 (fixed in 3.5.5).
    /// </summary>
    internal static Version MinimumOpenExr { get; set; } = new(3, 5, 5);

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

    /// <summary>
    /// The OpenEXR the staged tools carry, read from the names of its DLLs (the oldest one counts),
    /// or null when no name gives a version.
    /// </summary>
    public static Version? OpenExrVersion
    {
        get
        {
            try
            {
                return Directory.EnumerateFiles(ToolDirectory, "OpenEXR*.dll")
                    .Select(path => OpenExrNamePattern().Match(Path.GetFileName(path)))
                    .Where(match => match.Success)
                    .Select(match => new Version(Number(match, 1), Number(match, 2), Number(match, 3)))
                    .Min();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Whether multi-part and deep EXR stay away from the tools: their OpenEXR is older than
    /// <see cref="MinimumOpenExr"/>, or its version can't be read.
    /// </summary>
    public static bool HoldsExrBack => OpenExrVersion is not { } version || version < MinimumOpenExr;

    /// <summary>One sentence saying why EXR opens the usual way, or null when the tools take it.</summary>
    public static string? ExrHoldNote
        => OpenExrVersion switch
        {
            null => Strings.Format(nameof(Strings.OiioExrHeldUnknownFormat), MinimumOpenExr),
            var version when version < MinimumOpenExr => Strings.Format(nameof(Strings.OiioExrHeldOldFormat), version, MinimumOpenExr),
            _ => null,
        };

    /// <summary>That sentence for a file the tools would have opened but for their OpenEXR, or null.</summary>
    public static string? ExrHoldNoteFor(string path)
        => IsActive && IsMultiPartOrDeepExr(path) ? ExrHoldNote : null;

    /// <summary>
    /// DPX and Cineon always; EXR only when it has several parts or deep samples, which Magick.NET
    /// can't show, and the staged OpenEXR has the fixes.
    /// </summary>
    public static bool Handles(string path)
        => IsDpxOrCineon(path) || (IsMultiPartOrDeepExr(path) && !HoldsExrBack);

    public static bool IsDpxOrCineon(string path)
        => Path.GetExtension(path) is { } extension &&
           (extension.Equals(".dpx", StringComparison.OrdinalIgnoreCase) || extension.Equals(".cin", StringComparison.OrdinalIgnoreCase));

    private static bool IsMultiPartOrDeepExr(string path)
        => Path.GetExtension(path).Equals(".exr", StringComparison.OrdinalIgnoreCase) &&
           (ExrFlags(path) & (ExrMultipartFlag | ExrDeepFlag)) != 0;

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
            PruneRunFolders();
            var stopwatch = Stopwatch.StartNew();
            try
            {
                using var run = RunFolder.Create();
                var input = run.Bring(sourcePath, "input");
                var output = Path.Combine(run.Folder, "output" + CacheSuffix);
                var result = Run(BuildConversion(tool, input, output, ExrFlags(sourcePath)), run.Folder, ConversionLimit, BoundedProcessRunner.OperationOutputLimitBytes);
                if (result.Status != BoundedProcessStatus.Completed || result.ExitCode != 0 || !File.Exists(output))
                {
                    var reason = LastLine(result).Replace(input, name, StringComparison.OrdinalIgnoreCase);
                    LogSink.LogWarning("oiiotool could not convert {File}: {Status} exit {Exit}: {Error}", name, result.Status, result.ExitCode, reason);
                    throw result.TimedOut
                        ? new TimeoutException(Strings.Format(nameof(Strings.OiioTimedOutFormat), name, (int)ConversionLimit.TotalSeconds))
                        : new InvalidOperationException(Strings.Format(nameof(Strings.OiioFailedFormat), name, reason));
                }

                File.Move(output, target, overwrite: true);
                InheritFromItsFolder(target);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or Win32Exception)
            {
                // A run folder that can't be made or opened to the container fails like any other conversion.
                throw new InvalidOperationException(Strings.Format(nameof(Strings.OiioFailedFormat), name, ex.Message), ex);
            }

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
        var arguments = new List<string>(OneReaderPerFile) { "-a", sourcePath };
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

        try
        {
            using var run = RunFolder.Create();
            var input = run.Bring(sourcePath, "input");
            var result = Run(Start(tool, [.. OneReaderPerFile, "--info", "-v", input]), run.Folder, TimeSpan.FromMilliseconds(InfoTimeoutMilliseconds), InfoOutputLimitBytes);
            return result.Status == BoundedProcessStatus.Completed && result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StandardOutput)
                ? result.StandardOutput.Replace(input, sourcePath, StringComparison.OrdinalIgnoreCase).Replace("\r\n", "\n").Trim()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            LogSink.LogWarning(ex, "oiiotool could not list {File}", Path.GetFileName(sourcePath));
            return null;
        }
    }

    /// <summary>idiff's verdict on two pictures with its default thresholds (any pixel off by more than 1e-6 fails).</summary>
    public static OiioDifference Compare(string first, string second)
    {
        var tool = IDiff ?? throw new InvalidOperationException(Strings.Format(nameof(Strings.OiioMissingFormat), Path.GetFileName(first)));
        try
        {
            using var run = RunFolder.Create();
            var firstCopy = run.Bring(first, "first");
            var secondCopy = run.Bring(second, "second");
            var result = Run(Start(tool, [firstCopy, secondCopy]), run.Folder, ConversionLimit, InfoOutputLimitBytes);
            if (result.TimedOut)
                throw new TimeoutException(Strings.Format(nameof(Strings.OiioTimedOutFormat), Path.GetFileName(first), (int)ConversionLimit.TotalSeconds));
            if (result.Status == BoundedProcessStatus.StartFailed)
                throw new InvalidOperationException(result.StandardError);

            var output = (result.StandardOutput + "\n" + result.StandardError)
                .Replace(firstCopy, first, StringComparison.OrdinalIgnoreCase)
                .Replace(secondCopy, second, StringComparison.OrdinalIgnoreCase);
            return ParseDifference(result.ExitCode ?? -1, output);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException(ex.Message, ex);
        }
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

    // OpenEXR_v_3_5_2_OpenImageIO_v3_2.dll, and the same for OpenEXRCore and OpenEXRUtil.
    [GeneratedRegex(@"^OpenEXR(?:Core|Util)?_v_(\d{1,4})_(\d{1,4})_(\d{1,4})_", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OpenExrNamePattern();

    private static int Number(Match match, int group)
        => int.Parse(match.Groups[group].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);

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

        // The same reader rule for idiff, which has no switch for it. And OpenColorIO's built-in
        // config always: the container couldn't read one the user's OCIO variable points at.
        start.Environment["OPENIMAGEIO_OPTIONS"] = "try_all_readers=0";
        start.Environment.Remove("OCIO");
        return start;
    }

    /// <summary>
    /// Runs a tool offline in the plugins' AppContainer: it reaches its own folder, to read and
    /// run, and <paramref name="runFolder"/>, and nothing else of the user's. A tool that can't be
    /// started there comes back as <see cref="BoundedProcessStatus.StartFailed"/>.
    /// </summary>
    internal static BoundedProcessResult Run(ProcessStartInfo start, string runFolder, TimeSpan limit, int outputLimit)
    {
        start.Environment["TEMP"] = runFolder;
        start.Environment["TMP"] = runFolder;
        try
        {
            using var job = ChildProcessJob.Create(MemoryLimitBytes, OfflineSandbox.OpenImageIO);
            OfflineSandbox.OpenImageIO.Allow(Path.GetDirectoryName(start.FileName)!, FileSystemRights.ReadAndExecute);
            return BoundedProcessRunner.Run(start, (int)limit.TotalMilliseconds, outputLimit, outputLimit, job: job);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            LogSink.LogWarning(ex, "{Tool} could not start offline", Path.GetFileName(start.FileName));
            return new BoundedProcessResult(BoundedProcessStatus.StartFailed, null, string.Empty, ex.Message);
        }
    }

    /// <summary>
    /// A file moved out of a run folder keeps the entry that let the container change it. Giving
    /// it an empty access list of its own leaves only what the cache folder hands down.
    /// </summary>
    private static void InheritFromItsFolder(string path)
    {
        try
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
            new FileInfo(path).SetAccessControl(security);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            LogSink.LogDebug(ex, "The converted copy keeps the access list of its run folder");
        }
    }

    /// <summary>Run folders a crash left behind.</summary>
    private static void PruneRunFolders()
    {
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(CacheDirectory, RunPrefix + "*"))
            {
                if (DateTime.UtcNow - Directory.GetCreationTimeUtc(folder) > RunFolderLifetime)
                    Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSink.LogDebug(ex, "An old oiiotool run folder could not be removed");
        }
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

    /// <summary>
    /// A folder for one run: the only place the container may write, and where the pictures it
    /// reads are copied, since it can't read the user's folders.
    /// </summary>
    private sealed class RunFolder : IDisposable
    {
        private RunFolder(string folder) => Folder = folder;

        public string Folder { get; }

        public static RunFolder Create()
        {
            var run = new RunFolder(Path.Combine(CacheDirectory, RunPrefix + Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(run.Folder);
            try
            {
                OfflineSandbox.OpenImageIO.Allow(run.Folder, FileSystemRights.Modify);
                return run;
            }
            catch
            {
                run.Dispose();
                throw;
            }
        }

        /// <summary>Copies a picture in under a plain name with its own extension.</summary>
        public string Bring(string sourcePath, string name)
        {
            var copy = Path.Combine(Folder, name + Path.GetExtension(sourcePath).ToLowerInvariant());
            File.Copy(sourcePath, copy);
            File.SetAttributes(copy, FileAttributes.Normal);
            return copy;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogSink.LogDebug(ex, "Run folder {Folder} is left for the next prune", Folder);
            }
        }
    }
}
