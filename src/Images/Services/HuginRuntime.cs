using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using ImageMagick;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public enum HuginRunStatus { Done, NotFound, NoOverlap, Failed, TimedOut }

/// <summary>How a Hugin job ended: the picture it saved, or why it didn't.</summary>
public sealed record HuginRunResult(HuginRunStatus Status, string? OutputPath = null, string? Message = null);

/// <summary>Step <paramref name="Number"/> of <paramref name="Count"/> started; <paramref name="Label"/> says what it does.</summary>
public sealed record HuginProgress(int Number, int Count, string Label);

/// <summary>Runs one Hugin tool; the real one outside tests.</summary>
internal delegate BoundedProcessResult HuginToolRunner(string executable, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan limit, CancellationToken cancellationToken);

/// <summary>
/// V100-03 and V100-04: panorama stitching and exposure fusion through a Hugin the user installed (2026.0.0 tested). Images never
/// downloads or bundles it; it looks in the folder Settings names, else <c>%ProgramFiles%\Hugin\bin</c>.
/// Each tool of the chain (pto_gen, cpfind, cpclean, autooptimiser, pano_modify, nona, enblend)
/// is its own process in a job object with a memory cap and a time limit, started with an
/// argument list, never through a shell, on copies of the photos in a run folder that is deleted
/// afterwards. hugin_executor isn't used: it starts the other tools itself, which the job forbids.
/// </summary>
public static class HuginRuntime
{
    public const string TestedVersion = "2026.0.0";
    public const string DownloadPage = "https://hugin.sourceforge.io/download/";
    internal static readonly string[] PanoramaTools = ["pto_gen", "cpfind", "cpclean", "autooptimiser", "pano_modify", "nona", "enblend"];
    internal static readonly string[] FusionTools = ["align_image_stack", "enfuse"];
    private const long MemoryLimitBytes = 6L * 1024 * 1024 * 1024;
    private const string RunPrefix = "run-";
    private const string Project = "project.pto";
    private static readonly TimeSpan StepLimit = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RunFolderLifetime = TimeSpan.FromDays(1);
    private static readonly HashSet<string> HuginReadable = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".tif", ".tiff", ".png" };
    private static readonly ILogger LogSink = Log.Get("Images.Hugin");

    internal static string? RunDirectory { get; set; }

    internal static string? ProgramFilesFolder { get; set; }

    private static string? RunRoot => RunDirectory ?? AppStorage.TryGetAppDirectory("hugin-runs");

    /// <summary><c>%ProgramFiles%\Hugin\bin</c> when Hugin is installed there.</summary>
    public static string? DefaultBinFolder
    {
        get
        {
            var programFiles = ProgramFilesFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var folder = Path.Combine(programFiles, "Hugin", "bin");
            return HasTools(folder, PanoramaTools) ? folder : null;
        }
    }

    /// <summary>The folder Settings names when it holds the tools, else the default install.</summary>
    public static string? ResolveBinFolder(string? setting, IReadOnlyList<string> tools)
        => !string.IsNullOrWhiteSpace(setting) && HasTools(setting, tools) ? setting : DefaultBinFolder is { } folder && HasTools(folder, tools) ? folder : null;

    public static bool HasTools(string? folder, IEnumerable<string> tools)
        => !string.IsNullOrWhiteSpace(folder)
           && Path.IsPathFullyQualified(folder)
           && tools.All(tool => File.Exists(Path.Combine(folder, tool + ".exe")));

    /// <summary>Where a new picture made from <paramref name="firstPhoto"/> goes: beside it, never over a file.</summary>
    public static string OutputPathFor(string firstPhoto, string suffix)
    {
        var folder = Path.GetDirectoryName(firstPhoto)!;
        var stem = Path.GetFileNameWithoutExtension(firstPhoto) + " " + suffix;
        var path = Path.Combine(folder, stem + ".tif");
        for (var index = 2; File.Exists(path); index++)
            path = Path.Combine(folder, $"{stem} ({index.ToString(CultureInfo.InvariantCulture)}).tif");
        return path;
    }

    /// <summary>
    /// Stitches <paramref name="photos"/> into one picture at <paramref name="outputPath"/> (a TIFF
    /// with transparency where no photo reached). Cancel ends the running tool and removes the run folder.
    /// </summary>
    internal static HuginRunResult StitchPanorama(
        string? binFolder,
        IReadOnlyList<string> photos,
        string outputPath,
        IProgress<HuginProgress>? progress,
        CancellationToken cancellationToken,
        HuginToolRunner? runner = null)
    {
        ArgumentNullException.ThrowIfNull(photos);
        cancellationToken.ThrowIfCancellationRequested();
        if (!HasTools(binFolder, PanoramaTools))
            return new HuginRunResult(HuginRunStatus.NotFound);
        if (photos.Count < 2)
            return new HuginRunResult(HuginRunStatus.Failed, Strings.HuginNeedTwo);
        if (RunRoot is not { } runs)
            return new HuginRunResult(HuginRunStatus.Failed, Strings.MainToastEffectsUnavailable);

        runner ??= RunTool;
        PruneRunFolders(runs);
        var run = Path.Combine(runs, RunPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(run);
        try
        {
            const int steps = 8;
            progress?.Report(new HuginProgress(1, steps, Strings.HuginStepCopying));
            var inputs = BringPhotos(photos, run, cancellationToken);

            var chain = new (string Tool, string Label, string[] Arguments)[]
            {
                ("pto_gen", Strings.HuginStepProject, ["-o", Project, .. inputs]),
                ("cpfind", Strings.HuginStepMatching, ["--multirow", "-o", Project, Project]),
                ("cpclean", Strings.HuginStepCleaning, ["-o", Project, Project]),
                ("autooptimiser", Strings.HuginStepAligning, ["-a", "-m", "-l", "-s", "-o", Project, Project]),
                ("pano_modify", Strings.HuginStepFraming, ["--canvas=AUTO", "--crop=AUTO", "-o", Project, Project]),
                ("nona", Strings.HuginStepRemapping, ["-m", "TIFF_m", "-o", "remapped", Project]),
            };
            for (var index = 0; index < chain.Length; index++)
            {
                var (tool, label, arguments) = chain[index];
                progress?.Report(new HuginProgress(index + 2, steps, label));
                var failed = Step(runner, binFolder!, tool, arguments, run, cancellationToken);
                if (failed is not null)
                    return failed;
                if (tool == "cpclean" && ControlPointCount(Path.Combine(run, Project)) == 0)
                    return new HuginRunResult(HuginRunStatus.NoOverlap);
            }

            var remapped = Directory.EnumerateFiles(run, "remapped*.tif").Order(StringComparer.Ordinal).Select(Path.GetFileName).ToArray();
            if (remapped.Length == 0)
                return new HuginRunResult(HuginRunStatus.NoOverlap);
            progress?.Report(new HuginProgress(steps, steps, Strings.HuginStepBlending));
            var blend = remapped.Length == 1
                ? null
                : Step(runner, binFolder!, "enblend", ["--compression=LZW", "-o", "panorama.tif", .. remapped!], run, cancellationToken);
            if (blend is not null)
                return blend;

            var made = Path.Combine(run, remapped.Length == 1 ? remapped[0]! : "panorama.tif");
            if (!File.Exists(made))
                return new HuginRunResult(HuginRunStatus.Failed, Strings.HuginNoOutput);
            // A copy, so the picture takes its new folder's access list; never over an existing file.
            File.Copy(made, outputPath, overwrite: false);
            return new HuginRunResult(HuginRunStatus.Done, outputPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MagickException or InvalidOperationException or Win32Exception)
        {
            LogSink.LogWarning(ex, "The panorama could not be stitched");
            return new HuginRunResult(HuginRunStatus.Failed, ex.Message);
        }
        finally
        {
            TryDelete(run);
        }
    }

    /// <summary>
    /// V100-04: lines up a bracketed set (handheld shots too) with align_image_stack, then blends
    /// the best-exposed parts with enfuse into a 16-bit TIFF at <paramref name="outputPath"/>.
    /// RAW and other formats Hugin can't read are developed to 16-bit TIFFs first.
    /// </summary>
    internal static HuginRunResult MergeExposures(
        string? binFolder,
        IReadOnlyList<string> photos,
        string outputPath,
        IProgress<HuginProgress>? progress,
        CancellationToken cancellationToken,
        HuginToolRunner? runner = null)
    {
        ArgumentNullException.ThrowIfNull(photos);
        cancellationToken.ThrowIfCancellationRequested();
        if (!HasTools(binFolder, FusionTools))
            return new HuginRunResult(HuginRunStatus.NotFound);
        if (photos.Count < 2)
            return new HuginRunResult(HuginRunStatus.Failed, Strings.HuginNeedTwo);
        if (RunRoot is not { } runs)
            return new HuginRunResult(HuginRunStatus.Failed, Strings.MainToastEffectsUnavailable);

        runner ??= RunTool;
        PruneRunFolders(runs);
        var run = Path.Combine(runs, RunPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(run);
        try
        {
            const int steps = 3;
            progress?.Report(new HuginProgress(1, steps, Strings.HuginStepCopying));
            var inputs = BringPhotos(photos, run, cancellationToken);

            progress?.Report(new HuginProgress(2, steps, Strings.HuginStepAligningStack));
            var failed = Step(runner, binFolder!, "align_image_stack", ["-a", "aligned_", "-C", .. inputs], run, cancellationToken);
            var aligned = Directory.EnumerateFiles(run, "aligned_*.tif").Order(StringComparer.Ordinal).Select(Path.GetFileName).ToArray();
            // A tripod shot of a plain scene can have nothing to line up on; then the shots are
            // merged as they are, and the result says so.
            var lined = failed is null && aligned.Length == inputs.Count;
            if (failed is { Status: HuginRunStatus.TimedOut })
                return failed;
            if (!lined)
                LogSink.LogInformation("The exposures couldn't be lined up ({Message}); merging them as they are", failed?.Message ?? "missing aligned files");

            progress?.Report(new HuginProgress(3, steps, Strings.HuginStepFusing));
            string[] fuseInputs = lined ? aligned! : [.. inputs];
            failed = Step(runner, binFolder!, "enfuse", ["--depth=16", "--compression=LZW", "-o", "fused.tif", .. fuseInputs], run, cancellationToken);
            if (failed is not null)
                return failed;

            var made = Path.Combine(run, "fused.tif");
            if (!File.Exists(made))
                return new HuginRunResult(HuginRunStatus.Failed, Strings.HuginNoOutput);
            File.Copy(made, outputPath, overwrite: false);
            return new HuginRunResult(HuginRunStatus.Done, outputPath, lined ? null : Strings.HuginNotAligned);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MagickException or InvalidOperationException or Win32Exception)
        {
            LogSink.LogWarning(ex, "The exposures could not be merged");
            return new HuginRunResult(HuginRunStatus.Failed, ex.Message);
        }
        finally
        {
            TryDelete(run);
        }
    }

    /// <summary>
    /// Copies each photo in under a plain numbered name, since Hugin's project file can't hold every
    /// character a file name can. Formats Hugin can't read (RAW, HEIC, WebP) become 16-bit TIFFs
    /// with their EXIF, which carries the lens Hugin needs.
    /// </summary>
    internal static List<string> BringPhotos(IReadOnlyList<string> photos, string run, CancellationToken cancellationToken)
    {
        var names = new List<string>(photos.Count);
        for (var index = 0; index < photos.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = photos[index];
            var extension = Path.GetExtension(source).ToLowerInvariant();
            var name = index.ToString("0000", CultureInfo.InvariantCulture);
            if (HuginReadable.Contains(extension))
            {
                name += extension;
                File.Copy(source, Path.Combine(run, name));
                File.SetAttributes(Path.Combine(run, name), FileAttributes.Normal);
            }
            else
            {
                name += ".tif";
                using var image = MagickSafeReader.Read(source);
                image.AutoOrient();
                image.Depth = 16;
                image.Settings.Compression = CompressionMethod.LZW;
                image.Write(Path.Combine(run, name), MagickFormat.Tiff);
            }

            names.Add(name);
        }

        return names;
    }

    internal static int ControlPointCount(string project)
        => File.Exists(project) ? File.ReadLines(project).Count(line => line.StartsWith("c ", StringComparison.Ordinal)) : 0;

    private static HuginRunResult? Step(HuginToolRunner runner, string binFolder, string tool, IReadOnlyList<string> arguments, string run, CancellationToken cancellationToken)
    {
        var result = runner(Path.Combine(binFolder, tool + ".exe"), arguments, run, StepLimit, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (result is { Status: BoundedProcessStatus.Completed, ExitCode: 0 })
            return null;
        if (result.Status == BoundedProcessStatus.TimedOut)
            return new HuginRunResult(HuginRunStatus.TimedOut, Message: tool);

        var message = LastLine(result);
        LogSink.LogWarning("Hugin {Tool} failed ({Status}, exit {ExitCode}): {Message}", tool, result.Status, result.ExitCode, message);
        return new HuginRunResult(HuginRunStatus.Failed, Message: tool + ": " + message);
    }

    /// <summary>
    /// V140-374: the tools read the photos' copies and write in the run folder, offline in a container
    /// of their own, when Hugin is installed where every container may already read it (Program Files,
    /// where its installer puts it). Hugin keeps data in share\ beside bin\, so that's its whole folder.
    /// Installed anywhere else it runs outside, since the container would need a folder the user owns
    /// opened to it. Null runs it outside.
    /// </summary>
    internal static OfflineSandbox? ContainerFor(string executable, string workingDirectory)
    {
        var bin = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        var install = Path.GetFileName(bin).Equals("bin", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(bin) is { Length: > 3 } parent
            ? parent
            : bin;
        if (!OfflineSandbox.Hugin.CanAlreadyUse(install, FileSystemRights.ReadAndExecute))
        {
            LogSink.LogInformation("Hugin runs outside its container: {Folder} isn't open to containers", install);
            return null;
        }

        if (OfflineSandbox.Hugin.Allow(workingDirectory, FileSystemRights.Modify))
            return OfflineSandbox.Hugin;

        LogSink.LogWarning("Windows refused to open the run folder {Folder} to Hugin's container", workingDirectory);
        return null;
    }

    internal static BoundedProcessResult RunTool(string executable, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan limit, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment["TEMP"] = workingDirectory;
        start.Environment["TMP"] = workingDirectory;
        // One core stays free for the viewer.
        start.Environment["OMP_NUM_THREADS"] = Math.Max(1, Environment.ProcessorCount - 1).ToString(CultureInfo.InvariantCulture);

        CancellationTokenRegistration registration = default;
        try
        {
            using var job = ChildProcessJob.Create(MemoryLimitBytes, ContainerFor(executable, workingDirectory));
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
            LogSink.LogWarning(ex, "{Tool} could not start", Path.GetFileName(executable));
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
            LogSink.LogDebug(ex, "The Hugin tool had already ended");
        }
    }

    private static string LastLine(BoundedProcessResult result)
    {
        var text = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault()
               ?? Strings.Format(nameof(Strings.ExternalToolExitCodeFormat), result.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? result.Status.ToString());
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
            LogSink.LogDebug(ex, "Old Hugin run folders could not be listed");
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
}
