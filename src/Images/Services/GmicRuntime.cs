using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>One slider of a G'MIC filter. A value that <paramref name="ScalesWithSize"/> is a size in pixels, so the preview shrinks it with the picture.</summary>
public sealed record GmicParameter(string Label, double Minimum, double Maximum, double Default, double Step, bool ScalesWithSize = false, bool Whole = false)
{
    public string Format(double value) => Whole
        ? Math.Round(value).ToString("0", CultureInfo.CurrentCulture)
        : value.ToString("0.##", CultureInfo.CurrentCulture);
}

/// <summary>
/// A curated G'MIC filter: the command and its argument list, where <c>{0}</c>, <c>{1}</c> are the
/// slider values in order and every other number is fixed.
/// </summary>
public sealed record GmicFilter(string Id, string Title, string Category, string Command, string Arguments, IReadOnlyList<GmicParameter> Parameters)
{
    public override string ToString() => Title;

    public double[] Defaults() => Parameters.Select(parameter => parameter.Default).ToArray();

    /// <summary>The comma-joined values G'MIC reads, numbers only, in the invariant culture.</summary>
    internal string FormatArguments(IReadOnlyList<double> values, double scale = 1)
    {
        if (values.Count != Parameters.Count)
            throw new ArgumentException(Strings.GmicParameterCountMismatch, nameof(values));

        var formatted = new object[values.Count];
        for (var index = 0; index < values.Count; index++)
        {
            var parameter = Parameters[index];
            var value = Math.Clamp(values[index], parameter.Minimum, parameter.Maximum);
            if (parameter.ScalesWithSize)
                value *= scale;
            formatted[index] = parameter.Whole
                ? Math.Max(1, (int)Math.Round(value)).ToString(CultureInfo.InvariantCulture)
                : Math.Round(value, 3).ToString("0.###", CultureInfo.InvariantCulture);
        }

        return string.Format(CultureInfo.InvariantCulture, Arguments, formatted);
    }
}

public enum GmicRunStatus { Done, NotSet, NotGmic, Failed, TimedOut }

public sealed record GmicRunResult(GmicRunStatus Status, string? Message = null);

/// <summary>
/// V70-02: G'MIC filters through a gmic.exe the user picked (the command-line build from gmic.eu).
/// Images never searches PATH for it and never downloads it. The first run copies gmic.exe and the
/// DLLs beside it into the app's data folder, keyed by the exe's SHA-256, and runs only that copy:
/// offline in the AppContainer plugins use, in a job object with a memory cap, on a copy of the
/// picture in a run folder that is deleted afterwards. Values go to G'MIC as separate arguments,
/// never through a shell, and are formatted numbers only.
/// </summary>
public static partial class GmicRuntime
{
    public const string TestedVersion = "4.1.1";
    public const string DownloadPage = "https://gmic.eu/download.html";
    private const long MemoryLimitBytes = 4L * 1024 * 1024 * 1024;
    private const int MaxStagedFiles = 128;
    private const long MaxStagedBytes = 512L * 1024 * 1024;
    private const string CompleteMarker = ".complete";
    private const string RunPrefix = "run-";
    private static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RunFolderLifetime = TimeSpan.FromDays(1);
    private static readonly object StageGate = new();
    private static readonly ILogger LogSink = Log.Get("Images.Gmic");

    internal static string? StageDirectory { get; set; }

    internal static string? RunDirectory { get; set; }

    private static string? StageRoot => StageDirectory ?? AppStorage.TryGetAppDirectory("gmic");

    private static string? RunRoot => RunDirectory ?? AppStorage.TryGetAppDirectory("gmic-runs");

    /// <summary>The curated set, in the order the window lists it.</summary>
    public static IReadOnlyList<GmicFilter> Filters =>
    [
        new("denoise", Strings.GmicFilterDenoise, Strings.GmicCategoryRepair, "denoise", "{0},{1}",
        [
            new(Strings.GmicParameterRadius, 1, 10, 3, 0.5, ScalesWithSize: true),
            new(Strings.GmicParameterStrength, 2, 40, 8, 1)
        ]),
        new("smooth", Strings.GmicFilterSmooth, Strings.GmicCategoryRepair, "smooth", "{0},0.7,0.3,0.6,1.1",
        [
            new(Strings.GmicParameterStrength, 10, 200, 60, 5, ScalesWithSize: true)
        ]),
        new("local-contrast", Strings.GmicFilterLocalContrast, Strings.GmicCategoryDetail, "normalize_local", "{0},{1}",
        [
            new(Strings.GmicParameterAmount, 1, 10, 3, 0.5),
            new(Strings.GmicParameterRadius, 4, 64, 16, 1, ScalesWithSize: true, Whole: true)
        ]),
        new("sharpen", Strings.GmicFilterSharpen, Strings.GmicCategoryDetail, "sharpen", "{0}",
        [
            new(Strings.GmicParameterAmount, 50, 500, 150, 10)
        ]),
        new("painting", Strings.GmicFilterPainting, Strings.GmicCategoryArtistic, "kuwahara", "{0}",
        [
            new(Strings.GmicParameterBrushSize, 3, 21, 7, 1, ScalesWithSize: true, Whole: true)
        ]),
        new("cartoon", Strings.GmicFilterCartoon, Strings.GmicCategoryArtistic, "cartoon", "{0},150,20,0.25,1.5,{1}",
        [
            new(Strings.GmicParameterSmoothness, 1, 6, 3, 0.5, ScalesWithSize: true),
            new(Strings.GmicParameterColors, 4, 32, 8, 1, Whole: true)
        ]),
        new("pencil", Strings.GmicFilterPencil, Strings.GmicCategoryArtistic, "pencilbw", "{0},{1}",
        [
            new(Strings.GmicParameterStrokeSize, 0.1, 2, 0.3, 0.1, ScalesWithSize: true),
            new(Strings.GmicParameterAmount, 20, 200, 60, 5)
        ]),
        new("glow", Strings.GmicFilterGlow, Strings.GmicCategoryLight, "glow", "{0}%",
        [
            new(Strings.GmicParameterAmount, 0.5, 5, 1, 0.5)
        ]),
        new("old-photo", Strings.GmicFilterOldPhoto, Strings.GmicCategoryLight, "old_photo", "", [])
    ];

    /// <summary>
    /// The G'MIC version the program reports, or null when it isn't G'MIC or won't run. Runs the
    /// staged copy, offline, like a filter does.
    /// </summary>
    public static string? ProbeVersion(string? gmicPath, CancellationToken cancellationToken = default)
    {
        if (!IsUsablePath(gmicPath) || RunRoot is not { } runs)
            return null;

        try
        {
            var staged = Stage(gmicPath!);
            using var run = RunFolder.Create(runs);
            var result = RunOffline(Start(staged, run.Folder, ["version"]), run.Folder, ProbeLimit, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Status != BoundedProcessStatus.Completed || result.ExitCode != 0)
                return null;
            var match = VersionPattern().Match(result.StandardOutput + "\n" + result.StandardError);
            return match.Success && (result.StandardOutput + result.StandardError).Contains("GREYC", StringComparison.OrdinalIgnoreCase)
                ? match.Groups[1].Value
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            LogSink.LogWarning(ex, "G'MIC at {Path} could not be checked", gmicPath);
            return null;
        }
    }

    /// <summary>
    /// Runs <paramref name="filter"/> on <paramref name="inputPng"/> and writes <paramref name="outputPng"/>.
    /// <paramref name="scale"/> shrinks the pixel-sized values for a downscaled preview. Cancel ends G'MIC.
    /// </summary>
    public static GmicRunResult Run(
        string? gmicPath,
        GmicFilter filter,
        IReadOnlyList<double> values,
        string inputPng,
        string outputPng,
        double scale,
        TimeSpan limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(gmicPath))
            return new GmicRunResult(GmicRunStatus.NotSet);
        if (!IsUsablePath(gmicPath))
            return new GmicRunResult(GmicRunStatus.NotGmic, gmicPath);
        if (RunRoot is not { } runs)
            return new GmicRunResult(GmicRunStatus.Failed, Strings.MainToastEffectsUnavailable);

        var arguments = BuildArguments(filter, values, scale, IsSixteenBitPng(inputPng));
        PruneRunFolders(runs);
        try
        {
            var staged = Stage(gmicPath);
            using var run = RunFolder.Create(runs);
            File.Copy(inputPng, Path.Combine(run.Folder, "input.png"));
            var result = RunOffline(Start(staged, run.Folder, arguments), run.Folder, limit, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var produced = Path.Combine(run.Folder, "output.png");
            switch (result)
            {
                case { Status: BoundedProcessStatus.Completed, ExitCode: 0 } when File.Exists(produced):
                    // A copy, so the file takes the destination folder's access list.
                    File.Copy(produced, outputPng, overwrite: true);
                    return new GmicRunResult(GmicRunStatus.Done);
                case { Status: BoundedProcessStatus.TimedOut }:
                    return new GmicRunResult(GmicRunStatus.TimedOut);
                default:
                    var message = ErrorLine(result);
                    LogSink.LogWarning("G'MIC {Filter} failed ({Status}, exit {ExitCode}): {Message}", filter.Id, result.Status, result.ExitCode, message);
                    return new GmicRunResult(GmicRunStatus.Failed, message);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            LogSink.LogWarning(ex, "G'MIC {Filter} could not run", filter.Id);
            return new GmicRunResult(GmicRunStatus.Failed, ex.Message);
        }
    }

    /// <summary>
    /// G'MIC's own argument list: no network, the picture, the filter, then clamp and write. A
    /// 16-bit picture is brought to G'MIC's 0 to 255 range first and back after, so its depth is kept.
    /// </summary>
    internal static IReadOnlyList<string> BuildArguments(GmicFilter filter, IReadOnlyList<double> values, double scale, bool sixteenBit)
    {
        var arguments = new List<string> { "-v", "-1", "network", "-1", "input.png" };
        if (sixteenBit)
            arguments.AddRange(["div", "257"]);
        arguments.Add(filter.Command);
        var filterArguments = filter.FormatArguments(values, scale);
        if (filterArguments.Length > 0)
            arguments.Add(filterArguments);
        if (sixteenBit)
            arguments.AddRange(["mul", "257", "cut", "0,65535", "o", "output.png,ushort"]);
        else
            arguments.AddRange(["cut", "0,255", "o", "output.png,uchar"]);
        return arguments;
    }

    /// <summary>The edit-stack step: a kept result, like an 8BF filter's, plus what made it.</summary>
    public static IReadOnlyDictionary<string, string> ToEditParameters(GmicFilter filter, IReadOnlyList<double> values, string resultFileName)
        => new Dictionary<string, string>
        {
            ["result"] = resultFileName,
            ["filter"] = filter.Title,
            ["file"] = "gmic.exe",
            ["command"] = filter.Command + (filter.Parameters.Count == 0 && filter.Arguments.Length == 0 ? "" : " " + filter.FormatArguments(values)),
        };

    internal static bool IsUsablePath(string? path)
        => !string.IsNullOrWhiteSpace(path)
           && Path.IsPathFullyQualified(path)
           && string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase)
           && File.Exists(path);

    /// <summary>Bit depth from the PNG header; anything unreadable counts as 8-bit.</summary>
    internal static bool IsSixteenBitPng(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[25];
            return stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length
                   && header[1] == (byte)'P' && header[2] == (byte)'N' && header[3] == (byte)'G'
                   && header[24] == 16;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Copies the picked gmic.exe and the DLLs beside it into the app's data folder once per exe
    /// hash, and returns the copy. The container reads only this copy, never the user's folder.
    /// </summary>
    internal static string Stage(string gmicPath)
    {
        var root = StageRoot ?? throw new InvalidOperationException(Strings.GmicAppDataUnavailable);
        var hash = Sha256(gmicPath);
        var target = Path.Combine(root, hash[..16]);
        var exe = Path.Combine(target, Path.GetFileName(gmicPath));
        lock (StageGate)
        {
            if (File.Exists(Path.Combine(target, CompleteMarker)) && File.Exists(exe))
                return exe;

            var source = Path.GetDirectoryName(gmicPath)!;
            var files = Directory.EnumerateFiles(source, "*.dll").Prepend(gmicPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (files.Count > MaxStagedFiles || files.Sum(file => new FileInfo(file).Length) > MaxStagedBytes)
                throw new InvalidOperationException(Strings.Format(nameof(Strings.GmicFolderTooBigFormat), source));

            var partial = target + ".partial-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(partial);
            try
            {
                foreach (var file in files)
                    File.Copy(file, Path.Combine(partial, Path.GetFileName(file)));
                File.WriteAllText(Path.Combine(partial, CompleteMarker), hash);
                if (Directory.Exists(target))
                    Directory.Delete(target, recursive: true);
                Directory.Move(partial, target);
            }
            catch
            {
                TryDelete(partial);
                throw;
            }

            foreach (var old in Directory.EnumerateDirectories(root).Where(folder => !string.Equals(folder, target, StringComparison.OrdinalIgnoreCase)))
                TryDelete(old);
            OfflineSandbox.Gmic.Allow(root, FileSystemRights.ReadAndExecute);
            return exe;
        }
    }

    private static ProcessStartInfo Start(string staged, string runFolder, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(staged)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = runFolder,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        // G'MIC makes its resource folder (GMIC_PATH, else %APPDATA%\gmic) one path segment at a
        // time from the drive root, and the container can't see C:\Users, so it fails and hangs.
        // A relative path is the run folder itself, which already exists. One core stays free.
        start.Environment["GMIC_PATH"] = ".";
        start.Environment["TEMP"] = runFolder;
        start.Environment["TMP"] = runFolder;
        start.Environment["OMP_NUM_THREADS"] = Math.Max(1, Environment.ProcessorCount - 1).ToString(CultureInfo.InvariantCulture);
        return start;
    }

    private static BoundedProcessResult RunOffline(ProcessStartInfo start, string runFolder, TimeSpan limit, CancellationToken cancellationToken)
    {
        CancellationTokenRegistration registration = default;
        try
        {
            using var job = ChildProcessJob.Create(MemoryLimitBytes, OfflineSandbox.Gmic);
            OfflineSandbox.Gmic.Allow(runFolder, FileSystemRights.Modify);
            return BoundedProcessRunner.Run(
                start,
                (int)Math.Min(int.MaxValue, limit.TotalMilliseconds),
                BoundedProcessRunner.VersionProbeOutputLimitBytes,
                BoundedProcessRunner.VersionProbeOutputLimitBytes,
                started: process => registration = cancellationToken.Register(() => End(process)),
                job: job);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            LogSink.LogWarning(ex, "G'MIC could not start offline");
            return new BoundedProcessResult(BoundedProcessStatus.StartFailed, null, string.Empty, ex.Message);
        }
        finally
        {
            registration.Dispose();
        }
    }

    private static void End(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            LogSink.LogDebug(ex, "G'MIC had already ended");
        }
    }

    private static string ErrorLine(BoundedProcessResult result)
    {
        var text = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(candidate => candidate.Contains("Error", StringComparison.OrdinalIgnoreCase))
            ?? text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        return line ?? Strings.Format(nameof(Strings.ExternalToolExitCodeFormat), result.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? result.Status.ToString());
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void PruneRunFolders(string runs)
    {
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(runs, RunPrefix + "*"))
            {
                if (DateTime.UtcNow - Directory.GetCreationTimeUtc(folder) > RunFolderLifetime)
                    TryDelete(folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSink.LogDebug(ex, "Old G'MIC run folders could not be listed");
        }
    }

    private static void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSink.LogDebug(ex, "Could not remove {Folder}", folder);
        }
    }

    [GeneratedRegex(@"Version\s+(\d+\.\d+(?:\.\d+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    /// <summary>A folder for one run, the only place the container may write.</summary>
    private sealed class RunFolder : IDisposable
    {
        private RunFolder(string folder) => Folder = folder;

        public string Folder { get; }

        public static RunFolder Create(string root)
        {
            var run = new RunFolder(Path.Combine(root, RunPrefix + Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(run.Folder);
            return run;
        }

        public void Dispose() => TryDelete(Folder);
    }
}
