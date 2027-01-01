using System.Diagnostics;
using System.IO;
using ImageMagick;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <param name="Supported">False for a 32-bit filter or a file with no filter in it; <paramref name="Reason"/> says which.</param>
public sealed record FilterPlugin(string FilePath, string EntryPoint, string Category, string Title, bool Supported, string? Reason = null);

public enum FilterRunStatus { Applied, Canceled, Failed, NoHost }

public sealed record FilterRunResult(FilterRunStatus Status, string? Message = null);

/// <summary>
/// V70-03: Photoshop-compatible 8BF filters from a folder the user picks. Images.FilterHost.exe
/// (PSFilterHost, .NET Framework 4.8, 64-bit) lists and runs them in its own process inside a job
/// object, so a filter that crashes or hangs never takes the viewer with it. The viewer hands it
/// a PNG of the picture with its edits and reads a PNG back; the result joins the edit stack as a
/// <c>filter</c> step that points at a copy kept in the app's data folder.
/// </summary>
public static class FilterPluginService
{
    public const string HostFileName = "Images.FilterHost.exe";
    public const string OperationKind = "filter";
    private const long MemoryLimitBytes = 4L * 1024 * 1024 * 1024;
    private const int ListTimeoutMilliseconds = 60_000;
    // A filter's own dialog can stay open as long as the user likes; Cancel ends it sooner.
    private const int RunTimeoutMilliseconds = 2 * 60 * 60 * 1000;
    private const ushort MachineAmd64 = 0x8664;
    private const ushort MachineI386 = 0x014C;
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(FilterPluginService));

    public static string DefaultHostPath => Path.Combine(AppContext.BaseDirectory, HostFileName);

    /// <summary>Every .8bf under <paramref name="folder"/>: the 64-bit filters the host can run, and the rest marked as not supported.</summary>
    public static IReadOnlyList<FilterPlugin> List(string folder, string? hostPath = null, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(folder))
            return [];

        var files = Directory.EnumerateFiles(folder, "*.8bf", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var result = new List<FilterPlugin>();
        var sixtyFourBit = new List<string>();
        foreach (var file in files)
        {
            switch (ReadMachine(file))
            {
                case MachineAmd64:
                    sixtyFourBit.Add(file);
                    break;
                case MachineI386:
                    result.Add(Unsupported(file, FilterUnsupportedReason.ThirtyTwoBit));
                    break;
                default:
                    result.Add(Unsupported(file, FilterUnsupportedReason.NotAFilter));
                    break;
            }
        }

        if (sixtyFourBit.Count > 0)
        {
            var listed = RunHostList(folder, hostPath ?? DefaultHostPath, cancellationToken);
            result.AddRange(listed);
            foreach (var file in sixtyFourBit.Where(file => !listed.Any(filter => string.Equals(filter.FilePath, file, StringComparison.OrdinalIgnoreCase))))
                result.Add(Unsupported(file, FilterUnsupportedReason.NotAFilter));
        }

        return result
            .OrderBy(filter => filter.Supported ? 0 : 1)
            .ThenBy(filter => filter.Category, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(filter => filter.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Runs <paramref name="filter"/> on <paramref name="inputPng"/> and writes <paramref name="outputPng"/>.
    /// The filter's dialog opens over <paramref name="owner"/>. Cancel ends the host.
    /// </summary>
    public static FilterRunResult Run(FilterPlugin filter, string inputPng, string outputPng, IntPtr owner, string? hostPath = null, CancellationToken cancellationToken = default)
    {
        var host = hostPath ?? DefaultHostPath;
        if (!File.Exists(host))
            return new FilterRunResult(FilterRunStatus.NoHost);

        var start = NewStart(host);
        foreach (var argument in new[] { "run", filter.FilePath, filter.EntryPoint, inputPng, outputPng, owner.ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture) })
            start.ArgumentList.Add(argument);

        var result = RunHost(start, RunTimeoutMilliseconds, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return result switch
        {
            { Status: BoundedProcessStatus.Completed, ExitCode: 0 } when File.Exists(outputPng) => new FilterRunResult(FilterRunStatus.Applied),
            { Status: BoundedProcessStatus.Completed, ExitCode: 2 } => new FilterRunResult(FilterRunStatus.Canceled),
            { Status: BoundedProcessStatus.TimedOut } => new FilterRunResult(FilterRunStatus.Failed, Strings.FilterPluginTimedOut),
            _ => new FilterRunResult(FilterRunStatus.Failed, FirstLine(result.StandardError) ?? Strings.Format(nameof(Strings.ExternalToolExitCodeFormat), result.ExitCode))
        };
    }

    /// <summary>Where filter results are kept; null when the app data folder can't be made.</summary>
    public static string? ResultFolder => AppStorage.TryGetAppDirectory("filter-results");

    /// <summary>The edit-stack step for a result kept as <paramref name="resultFileName"/> in <see cref="ResultFolder"/>.</summary>
    public static IReadOnlyDictionary<string, string> ToEditParameters(FilterPlugin filter, string resultFileName)
        => new Dictionary<string, string>
        {
            ["result"] = resultFileName,
            ["filter"] = filter.Title,
            ["file"] = Path.GetFileName(filter.FilePath),
        };

    /// <summary>
    /// Replaces the picture with the kept result. A result that is missing, or whose size no longer
    /// matches because an earlier step changed, is skipped so the rest of the stack still shows.
    /// </summary>
    internal static void Apply(MagickImage image, IReadOnlyDictionary<string, string> parameters)
    {
        if (!parameters.TryGetValue("result", out var name) || name.Length == 0 ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || ResultFolder is not { } folder)
            return;
        var path = Path.Combine(folder, name);
        if (!File.Exists(path))
        {
            Log.LogWarning("The filter result {Name} is missing; showing the picture without it", name);
            return;
        }

        using var result = MagickSafeReader.Read(path);
        if (result.Width != image.Width || result.Height != image.Height)
        {
            Log.LogWarning("The filter result {Name} is {Width}x{Height}, the picture is now {PictureWidth}x{PictureHeight}; skipped",
                name, result.Width, result.Height, image.Width, image.Height);
            return;
        }
        image.Composite(result, CompositeOperator.Copy);
    }

    internal static ushort ReadMachine(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream);
            if (stream.Length < 0x40 || reader.ReadUInt16() != 0x5A4D)
                return 0;
            stream.Position = 0x3C;
            var peOffset = reader.ReadInt32();
            if (peOffset <= 0 || peOffset > stream.Length - 6)
                return 0;
            stream.Position = peOffset;
            return reader.ReadUInt32() == 0x00004550 ? reader.ReadUInt16() : (ushort)0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.LogInformation(ex, "Could not read {Path}", path);
            return 0;
        }
    }

    private static List<FilterPlugin> RunHostList(string folder, string host, CancellationToken cancellationToken)
    {
        if (!File.Exists(host))
        {
            Log.LogWarning("{Host} is missing, so 64-bit filters can't be listed", HostFileName);
            return [];
        }

        var start = NewStart(host);
        start.ArgumentList.Add("list");
        start.ArgumentList.Add(folder);
        var result = RunHost(start, ListTimeoutMilliseconds, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (result.Status != BoundedProcessStatus.Completed || result.ExitCode != 0)
        {
            Log.LogWarning("Listing filters in {Folder} ended with {Status} {ExitCode}: {Error}", folder, result.Status, result.ExitCode, result.StandardError.Trim());
            return [];
        }

        return result.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('\t'))
            .Where(parts => parts.Length == 4)
            .Select(parts => new FilterPlugin(parts[0], parts[1], parts[2], parts[3], true))
            .ToList();
    }

    private static ProcessStartInfo NewStart(string host)
        => new(host)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(host)!,
        };

    private static BoundedProcessResult RunHost(ProcessStartInfo start, int timeoutMilliseconds, CancellationToken cancellationToken)
    {
        CancellationTokenRegistration registration = default;
        // The filter's own dialog opens over the Images window, a handle of another process, so
        // that one restriction is lifted here; the clipboard and the rest stay closed (V140-356).
        using var job = ChildProcessJob.Create(MemoryLimitBytes, uiLimits: ChildProcessJob.AllUiLimits & ~ChildProcessJob.UiLimitHandles);
        try
        {
            return BoundedProcessRunner.Run(
                start,
                timeoutMilliseconds,
                BoundedProcessRunner.OperationOutputLimitBytes,
                BoundedProcessRunner.VersionProbeOutputLimitBytes,
                started: process => registration = cancellationToken.Register(() => End(process)),
                job: job);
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
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.LogDebug(ex, "The filter host had already ended");
        }
    }

    private static FilterPlugin Unsupported(string file, FilterUnsupportedReason reason)
        => new(file, "", "", Path.GetFileNameWithoutExtension(file), false, reason == FilterUnsupportedReason.ThirtyTwoBit
            ? Localization.Strings.FilterPluginsThirtyTwoBit
            : Localization.Strings.FilterPluginsNotAFilter);

    private static string? FirstLine(string text)
        => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();

    private enum FilterUnsupportedReason { ThirtyTwoBit, NotAFilter }
}
