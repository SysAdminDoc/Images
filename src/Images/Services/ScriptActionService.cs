using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ImageMagick;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>A script step that could not run on a picture. The message is for the run log.</summary>
public sealed class ScriptActionException(string message) : InvalidOperationException(message);

/// <summary>What a script did to one picture. <see cref="Pixels"/> is set only when it changed them.</summary>
public sealed class ScriptRunResult(MagickImage? pixels, string? newName, IReadOnlyList<string> log) : IDisposable
{
    public MagickImage? Pixels { get; private set; } = pixels;
    public string? NewName { get; } = newName;
    public IReadOnlyList<string> Log { get; } = log;

    /// <summary>Hands the changed pixels to the caller, who disposes them from then on.</summary>
    public MagickImage? TakePixels()
    {
        var taken = Pixels;
        Pixels = null;
        return taken;
    }

    public void Dispose() => Pixels?.Dispose();
}

/// <summary>
/// C# scripts the user puts in %LOCALAPPDATA%\Images\scripts and runs as a macro step. Each one is
/// off until the user turns it on in Settings, which pins the SHA-256 of the file; a script that
/// changes after that turns itself off. Scripts compile and run in Images.ScriptHost.exe, started
/// once per batch in a job object with a memory limit, and each picture has a time limit. The host
/// runs in the offline AppContainer (<see cref="OfflineSandbox"/>): no network, and of the user's
/// files only its own folder and the run folder, never the Data folder a portable copy keeps there.
/// </summary>
public sealed partial class ScriptActionService
{
    public const string HostFileName = "Images.ScriptHost.exe";
    public const string ScriptExtension = ".csx";
    public const int MaxScriptBytes = 256 * 1024;
    public const int MaxPixels = 100_000_000;
    public const long DefaultMemoryLimitBytes = 2L * 1024 * 1024 * 1024;
    public static readonly TimeSpan DefaultItemDeadline = TimeSpan.FromSeconds(30);

    private const int MaxScripts = 128;
    private static readonly JsonSerializerOptions PinJson = new(JsonSerializerDefaults.Web);
    private static readonly object PinLock = new();
    private static int _runFolderSwept;

    private readonly SettingsService _settings;
    private readonly Func<string?> _getScriptRoot;
    private readonly Func<string?> _getRunRoot;
    private readonly string _hostPath;
    private readonly string _sampleRoot;

    public ScriptActionService(
        SettingsService settings,
        string? scriptRoot = null,
        string? hostPath = null,
        string? runRoot = null,
        string? sampleRoot = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _getScriptRoot = scriptRoot is null ? () => AppDataPath("scripts") : () => scriptRoot;
        _getRunRoot = runRoot is null ? () => AppDataPath("script-runs") : () => runRoot;
        _hostPath = hostPath ?? Path.Combine(AppContext.BaseDirectory, HostFileName);
        _sampleRoot = sampleRoot ?? Path.Combine(AppContext.BaseDirectory, "ScriptSamples");
    }

    /// <summary>How long a script may take on one picture before its host is ended.</summary>
    internal TimeSpan ItemDeadline { get; init; } = DefaultItemDeadline;

    /// <summary>How long compiling may take, the host's first start included.</summary>
    internal TimeSpan CompileDeadline { get; init; } = TimeSpan.FromSeconds(60);

    internal long MemoryLimitBytes { get; init; } = DefaultMemoryLimitBytes;

    /// <summary>Raised with the host's process id once it is in its job. For tests.</summary>
    internal event Action<int>? HostStarted;

    /// <summary>Where scripts go. Not created until the user asks to open it or adds the samples.</summary>
    public string? ScriptRoot => _getScriptRoot();

    public IReadOnlyList<PluginInfo> Discover()
    {
        var root = ScriptRoot;
        if (root is null || !Directory.Exists(root))
            return [];

        Dictionary<string, ScriptPin> pins;
        lock (PinLock)
            pins = ReadPins();

        try
        {
            return new DirectoryInfo(root).EnumerateFiles("*" + ScriptExtension, SearchOption.TopDirectoryOnly)
                .Where(file => NamePattern().IsMatch(file.Name))
                .OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxScripts)
                .Select(file => Inspect(file.Name, pins))
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A folder that can't be read lists nothing; Refresh tries again.
            return [];
        }
    }

    /// <summary>Turns a script on, pinned to the SHA-256 it has now, or off.</summary>
    public PluginInfo SetEnabled(string name, bool enabled)
    {
        var file = Read(name);
        lock (PinLock)
        {
            var pins = ReadPins();
            pins.Remove(name);
            if (enabled && file.Problem == PluginProblem.None)
                pins[name] = new ScriptPin(file.Sha256!, Changed: false);
            WritePins(pins);
            return Inspect(name, pins);
        }
    }

    /// <summary>The scripts that are on, read from settings without touching their files.</summary>
    public IReadOnlyList<string> EnabledScripts()
    {
        lock (PinLock)
        {
            return ReadPins()
                .Where(pin => !pin.Value.Changed)
                .Select(pin => pin.Key)
                .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }
    }

    /// <summary>Copies the sample scripts that ship with Images into the scripts folder, off.</summary>
    public int AddSamples()
    {
        var root = ScriptRoot ?? throw new IOException(Strings.SettingsScriptsNoFolder);
        Directory.CreateDirectory(root);
        var added = 0;
        if (!Directory.Exists(_sampleRoot))
            return 0;

        foreach (var sample in Directory.EnumerateFiles(_sampleRoot, "*" + ScriptExtension))
        {
            var target = Path.Combine(root, Path.GetFileName(sample));
            if (File.Exists(target))
                continue;
            File.Copy(sample, target);
            added++;
        }

        return added;
    }

    /// <summary>One batch: each script it uses gets one host, started on first use.</summary>
    public ScriptBatch OpenBatch() => new(this);

    private PluginInfo Inspect(string name, Dictionary<string, ScriptPin> pins)
    {
        var file = Read(name);
        var state = PluginState.Off;
        if (file.Problem != PluginProblem.None)
            state = PluginState.Unusable;
        else if (pins.TryGetValue(name, out var pin))
            state = pin.Changed || !string.Equals(pin.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase)
                ? PluginState.ChangedSinceEnabled
                : PluginState.On;

        var manifest = new PluginManifest(name, name, "", "script", name, file.Description, 0, 0);
        return new PluginInfo(name, ScriptRoot ?? "", manifest, state, file.Problem, null, file.Sha256);
    }

    /// <summary>The script's bytes, read once: what is hashed is exactly what gets compiled.</summary>
    private ScriptFile Read(string name)
    {
        var root = ScriptRoot;
        if (root is null || string.IsNullOrWhiteSpace(name) || !NamePattern().IsMatch(name) ||
            !string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal))
            throw new FileNotFoundException(Strings.Format(nameof(Strings.ScriptRunMissingFormat), name));

        var info = new FileInfo(Path.Combine(root, name));
        if (!info.Exists)
            throw new FileNotFoundException(Strings.Format(nameof(Strings.ScriptRunMissingFormat), name));
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            return new ScriptFile(PluginProblem.ScriptLink, null, null, "");

        try
        {
            using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxScriptBytes)
                return new ScriptFile(PluginProblem.ScriptTooLarge, null, null, "");
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            var source = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('\uFEFF');
            return new ScriptFile(PluginProblem.None, Convert.ToHexString(SHA256.HashData(bytes)), source, FirstComment(source));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return new ScriptFile(PluginProblem.Unreadable, null, null, "");
        }
    }

    /// <summary>Loads a script for a run: it must be on and unchanged since it was turned on.</summary>
    internal ScriptFile ReadForRun(string name)
    {
        var file = Read(name);
        lock (PinLock)
        {
            var pins = ReadPins();
            if (!pins.TryGetValue(name, out var pin))
                throw new ScriptActionException(Strings.Format(nameof(Strings.ScriptRunNotEnabledFormat), name));
            if (pin.Changed || file.Problem != PluginProblem.None ||
                !string.Equals(pin.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                if (!pin.Changed)
                {
                    pins[name] = pin with { Changed = true };
                    WritePins(pins);
                }

                throw new ScriptActionException(Strings.Format(nameof(Strings.ScriptRunTurnedOffFormat), name));
            }
        }

        return file;
    }

    internal ScriptHostConnection StartHost(string workFolder)
    {
        if (!File.Exists(_hostPath))
            throw new ScriptActionException(Strings.Format(nameof(Strings.ScriptRunNoHostFormat), HostFileName));
        return ScriptHostConnection.Start(_hostPath, MemoryLimitBytes, workFolder, HostStarted);
    }

    internal string CreateRunFolder()
    {
        var runRoot = _getRunRoot() ?? throw new ScriptActionException(Strings.PluginRunNoWorkFolder);
        Directory.CreateDirectory(runRoot);
        SweepOldRuns(runRoot);
        var folder = Path.Combine(runRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static string FirstComment(string source)
    {
        var first = source.Split('\n', 2)[0].Trim();
        return first.StartsWith("//", StringComparison.Ordinal) ? first[2..].Trim() : "";
    }

    private Dictionary<string, ScriptPin> ReadPins()
    {
        var json = _settings.GetString(Keys.EnabledScripts);
        if (string.IsNullOrWhiteSpace(json))
            return new Dictionary<string, ScriptPin>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var pins = JsonSerializer.Deserialize<Dictionary<string, ScriptPin>>(json, PinJson);
            return new Dictionary<string, ScriptPin>(
                (pins ?? []).Where(pin => pin.Value is { Sha256.Length: 64 } && NamePattern().IsMatch(pin.Key)),
                StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new Dictionary<string, ScriptPin>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void WritePins(Dictionary<string, ScriptPin> pins)
        => _settings.SetString(Keys.EnabledScripts, JsonSerializer.Serialize(pins, PinJson));

    // A host that was ended can leave its run folder behind if a file in it was still open.
    private static void SweepOldRuns(string runRoot)
    {
        if (Interlocked.Exchange(ref _runFolderSwept, 1) != 0)
            return;

        var cutoff = DateTime.UtcNow - TimeSpan.FromDays(1);
        try
        {
            foreach (var folder in new DirectoryInfo(runRoot).EnumerateDirectories())
            {
                if (folder.LastWriteTimeUtc < cutoff)
                    TryDeleteDirectory(folder.FullName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next start tries again.
        }
    }

    internal static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Swept on a later start.
        }
    }

    private static string? AppDataPath(string name)
        => AppStorage.TryGetAppDirectory() is { } root ? Path.Combine(root, name) : null;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 ._()-]{0,95}\.csx$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    private sealed record ScriptPin(string Sha256, bool Changed);

    internal sealed record ScriptFile(PluginProblem Problem, string? Sha256, string? Source, string Description);
}

/// <summary>
/// The scripts one macro run uses. Each is read, checked against its pin and compiled once, in a
/// host of its own that serves picture after picture. A script that runs out of time is not run
/// again in this batch; one whose host stops twice is not either.
/// </summary>
public sealed class ScriptBatch : IDisposable
{
    private const int MaxHostStops = 2;
    private readonly ScriptActionService _service;
    private readonly Dictionary<string, LoadedScript> _scripts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger _log = Log.For<ScriptBatch>();
    private string? _runFolder;
    private int _items;
    private bool _disposed;

    internal ScriptBatch(ScriptActionService service) => _service = service;

    /// <summary>Checks that <paramref name="name"/> is on and compiles, without running it.</summary>
    public void Prepare(string name, CancellationToken cancellationToken = default)
        => Load(name, cancellationToken);

    /// <summary>Runs <paramref name="name"/> on the first frame of <paramref name="path"/>, turned upright.</summary>
    public ScriptRunResult Run(string name, string path, CancellationToken cancellationToken = default)
    {
        var script = Load(name, cancellationToken);
        using var image = MagickSafeReader.Read(path);
        CodecMetadata.Restore(path, [image]);
        return RunOn(script, path, image, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="name"/> on a picture already in memory, as the steps before it left it,
    /// turned upright. <paramref name="path"/> is the file it came from. The picture is not changed.
    /// </summary>
    public ScriptRunResult Run(string name, string path, MagickImage picture, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(picture);
        var script = Load(name, cancellationToken);
        using var image = (MagickImage)picture.Clone();
        return RunOn(script, path, image, cancellationToken);
    }

    // Turns the picture upright and may change its colour space, so callers pass one they own.
    private ScriptRunResult RunOn(LoadedScript script, string path, MagickImage image, CancellationToken cancellationToken)
    {
        var name = script.Name;
        var host = script.Host ?? Compile(script, cancellationToken);
        var folder = Path.Combine(RunFolder(), (++_items).ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        try
        {
            var copyPath = Path.Combine(folder, Path.GetFileName(path));
            File.Copy(path, copyPath);
            image.AutoOrient();
            var converted = !IsRgbOrGray(image.ColorSpace);
            if (converted)
                image.ColorSpace = ColorSpace.sRGB;
            if ((long)image.Width * image.Height > ScriptActionService.MaxPixels)
                throw new ScriptActionException(Strings.Format(nameof(Strings.ScriptRunTooLargeFormat), name, ScriptActionService.MaxPixels / 1_000_000));

            var pixelsPath = Path.Combine(folder, "in.bgra");
            using (var pixels = image.GetPixels())
                File.WriteAllBytes(pixelsPath, pixels.ToByteArray(PixelMapping.BGRA) ?? []);
            var outputPath = Path.Combine(folder, "out.bgra");

            var reply = Send(script, host, new
            {
                type = "run",
                fileName = Path.GetFileName(path),
                copyPath,
                pixelsPath,
                width = (int)image.Width,
                height = (int)image.Height,
                outputPixelsPath = outputPath,
                metadata = ReadMetadata(image),
            }, _service.ItemDeadline, cancellationToken);

            if (reply.OutOfMemory)
            {
                HostStopped(script, Strings.Format(nameof(Strings.ScriptRunOutOfMemoryFormat), name, _service.MemoryLimitBytes / (1024 * 1024)));
                throw new ScriptActionException(Strings.Format(nameof(Strings.ScriptRunOutOfMemoryFormat), name, _service.MemoryLimitBytes / (1024 * 1024)));
            }

            if (!reply.Ok)
                throw new ScriptActionException(reply.ErrorLine is { } line
                    ? Strings.Format(nameof(Strings.ScriptRunFailedAtLineFormat), name, line, reply.Error)
                    : Strings.Format(nameof(Strings.ScriptRunFailedFormat), name, reply.Error));

            var changed = reply.PixelsChanged ? ReadChangedPixels(image, converted, outputPath, reply.Width, reply.Height, name) : null;
            return new ScriptRunResult(changed, string.IsNullOrWhiteSpace(reply.NewName) ? null : reply.NewName.Trim(), reply.Log ?? []);
        }
        finally
        {
            ScriptActionService.TryDeleteDirectory(folder);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var script in _scripts.Values)
            script.Host?.Dispose();
        _scripts.Clear();
        if (_runFolder is not null)
            ScriptActionService.TryDeleteDirectory(_runFolder);
    }

    private LoadedScript Load(string name, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(name))
            throw new ScriptActionException(Strings.ScriptRunNoScript);

        if (_scripts.TryGetValue(name, out var loaded))
        {
            if (loaded.CompileError is { } error)
                throw new ScriptActionException(error);
            if (loaded.Stopped is { } stopped)
                throw new ScriptActionException(Strings.Format(nameof(Strings.ScriptRunStoppedEarlierFormat), name, stopped));
            return loaded;
        }

        ScriptActionService.ScriptFile file;
        try
        {
            file = _service.ReadForRun(name);
        }
        catch (FileNotFoundException ex)
        {
            throw new ScriptActionException(ex.Message);
        }

        loaded = new LoadedScript(name, file.Source!);
        _scripts[name] = loaded;
        Compile(loaded, cancellationToken);
        return loaded;
    }

    private ScriptHostConnection Compile(LoadedScript script, CancellationToken cancellationToken)
    {
        var host = _service.StartHost(RunFolder());
        script.Host = host;
        var reply = Send(script, host, new { type = "compile", scriptName = script.Name, source = script.Source }, _service.CompileDeadline, cancellationToken);
        if (reply.Ok)
            return host;

        var first = reply.Errors?.FirstOrDefault();
        script.CompileError = first is null
            ? Strings.Format(nameof(Strings.ScriptRunFailedFormat), script.Name, reply.Error)
            : Strings.Format(
                nameof(Strings.ScriptCompileErrorFormat),
                script.Name,
                first.Line,
                first.Column,
                $"{first.Code}: {first.Message}");
        script.Host = null;
        host.Dispose();
        throw new ScriptActionException(script.CompileError);
    }

    private HostReply Send(LoadedScript script, ScriptHostConnection host, object request, TimeSpan deadline, CancellationToken cancellationToken)
    {
        try
        {
            return host.Send(request, deadline, cancellationToken);
        }
        catch (ScriptHostStoppedException ex) when (ex.TimedOut)
        {
            var message = Strings.Format(nameof(Strings.ScriptRunTimedOutFormat), script.Name, deadline.TotalSeconds);
            script.Stopped = message;
            script.Host = null;
            host.Dispose();
            throw new ScriptActionException(message);
        }
        catch (ScriptHostStoppedException ex)
        {
            var message = Strings.Format(nameof(Strings.ScriptRunHostStoppedFormat), script.Name, ex.Message);
            HostStopped(script, message);
            throw new ScriptActionException(message);
        }
        catch (OperationCanceledException)
        {
            script.Host = null;
            host.Dispose();
            throw;
        }
    }

    private void HostStopped(LoadedScript script, string message)
    {
        _log.LogWarning("Script host for {Script} stopped: {Message}", script.Name, message);
        script.Host?.Dispose();
        script.Host = null;
        if (++script.HostStops >= MaxHostStops)
            script.Stopped = message;
    }

    private string RunFolder() => _runFolder ??= _service.CreateRunFolder();

    private static MagickImage ReadChangedPixels(MagickImage source, bool converted, string path, int width, int height, string name)
    {
        var info = new FileInfo(path);
        if (width < 1 || height < 1 || (long)width * height > ScriptActionService.MaxPixels ||
            !info.Exists || info.Length != (long)width * height * 4)
            throw new ScriptActionException(Strings.Format(nameof(Strings.ScriptRunBadPixelsFormat), name));

        var bytes = File.ReadAllBytes(path);
        var result = new MagickImage(bytes, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.BGRA));
        if (!source.HasAlpha && AllOpaque(bytes))
            result.Alpha(AlphaAction.Off);
        foreach (var profileName in source.ProfileNames)
        {
            // A colour profile describes the old pixels only when they were sent as they were.
            if (converted && profileName is "icc" or "icm")
                continue;
            if (source.GetProfile(profileName) is { } profile)
                result.SetProfile(profile);
        }

        result.Density = source.Density;
        EditedMetadata.Refresh(result);
        return result;
    }

    private static bool AllOpaque(byte[] bgra)
    {
        for (var i = 3; i < bgra.Length; i += 4)
        {
            if (bgra[i] != 255)
                return false;
        }

        return true;
    }

    private static bool IsRgbOrGray(ColorSpace space)
        => space is ColorSpace.sRGB or ColorSpace.RGB or ColorSpace.scRGB or ColorSpace.Gray or ColorSpace.LinearGray or
            ColorSpace.Adobe98 or ColorSpace.DisplayP3 or ColorSpace.ProPhoto or ColorSpace.Transparent;

    /// <summary>The picture's EXIF values as text, keyed by tag name, such as DateTimeOriginal.</summary>
    internal static Dictionary<string, string> ReadMetadata(IMagickImage<float> image)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Format"] = image.Format.ToString(),
        };
        if (image.GetExifProfile() is not { } exif)
            return values;

        foreach (var value in exif.Values)
        {
            if (values.Count >= 256)
                break;
            var text = value.GetValue() switch
            {
                string s => s.TrimEnd('\0').Trim(),
                Array => null,
                var other => Convert.ToString(other, CultureInfo.InvariantCulture),
            };
            if (!string.IsNullOrEmpty(text) && text.Length <= 1024)
                values.TryAdd(value.Tag.ToString(), text);
        }

        return values;
    }

    private sealed class LoadedScript(string name, string source)
    {
        public string Name { get; } = name;
        public string Source { get; } = source;
        public ScriptHostConnection? Host { get; set; }
        public string? CompileError { get; set; }
        public string? Stopped { get; set; }
        public int HostStops { get; set; }
    }
}

internal sealed class HostReply
{
    public string Type { get; set; } = "";
    public bool Ok { get; set; }
    public List<HostCompileError>? Errors { get; set; }
    public string? Error { get; set; }
    public int? ErrorLine { get; set; }
    public bool OutOfMemory { get; set; }
    public bool PixelsChanged { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string? NewName { get; set; }
    public List<string>? Log { get; set; }
}

internal sealed class HostCompileError
{
    public int Line { get; set; }
    public int Column { get; set; }
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
}

internal sealed class ScriptHostStoppedException(string message, bool timedOut) : IOException(message)
{
    public bool TimedOut { get; } = timedOut;
}

/// <summary>One running Images.ScriptHost.exe: a JSON line out, a JSON line back.</summary>
internal sealed class ScriptHostConnection : IDisposable
{
    private const int MaxReplyChars = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly JobProcess _child;
    private readonly Process _process;
    private readonly ChildProcessJob _job;
    private readonly StringBuilder _errors = new();
    private bool _broken;

    private ScriptHostConnection(JobProcess child, ChildProcessJob job)
    {
        _child = child;
        _process = child.Process;
        _job = job;
    }

    public static ScriptHostConnection Start(string hostPath, long memoryLimitBytes, string workFolder, Action<int>? started)
    {
        var start = new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workFolder,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        start.Environment["TEMP"] = workFolder;
        start.Environment["TMP"] = workFolder;
        // The runtime is told a heap limit below the job's, with room for the compiler's own memory:
        // a script that allocates without bound gets OutOfMemoryException, which the host reports,
        // instead of the job ending it.
        var heapLimit = Math.Max(memoryLimitBytes / 2, memoryLimitBytes - 256L * 1024 * 1024);
        start.Environment["DOTNET_GCHeapHardLimit"] = "0x" + heapLimit.ToString("X", CultureInfo.InvariantCulture);

        ChildProcessJob? job = null;
        JobProcess? child = null;
        try
        {
            // A portable copy keeps its settings, library and catalog in a Data folder beside the
            // host, so that one stays closed. The run folder inside it is opened on its own below.
            OfflineSandbox.AllowProgramFolder(hostPath, AppStorage.PortableDataFolderName, FileSystemRights.ReadAndExecute);
            // Only this run's folder (V140-352), so a script can't read or change another run's copies.
            // Older versions opened the whole runs folder, so that entry is taken back first.
            var runFolder = Path.GetFullPath(workFolder);
            OfflineSandbox.Scripts.Revoke(Path.GetDirectoryName(runFolder)!);
            OfflineSandbox.Scripts.Allow(runFolder, FileSystemRights.Modify);
            job = ChildProcessJob.Create(memoryLimitBytes, OfflineSandbox.Scripts);
            child = job.Start(start);
            var host = new ScriptHostConnection(child, job);
            child.PumpErrorLines(host.RememberError);
            started?.Invoke(child.Id);
            return host;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            TryKill(child?.Process);
            child?.Dispose();
            job?.Dispose();
            throw new ScriptActionException(Strings.Format(nameof(Strings.ScriptRunHostCouldNotStartFormat), ex.Message));
        }
    }

    public HostReply Send(object request, TimeSpan deadline, CancellationToken cancellationToken)
    {
        if (_broken)
            throw new ScriptHostStoppedException(Describe(), timedOut: false);

        const int running = 0, answered = 1, late = 2, cancelled = 3;
        var state = running;
        string? line;
        using (var timer = new Timer(_ =>
               {
                   if (Interlocked.CompareExchange(ref state, late, running) == running)
                       TryKill(_process);
               }))
        using (cancellationToken.Register(() =>
               {
                   if (Interlocked.CompareExchange(ref state, cancelled, running) == running)
                       TryKill(_process);
               }))
        {
            try
            {
                timer.Change(deadline, Timeout.InfiniteTimeSpan);
                _child.StandardInput.Write(JsonSerializer.Serialize(request, Json));
                _child.StandardInput.Write('\n');
                _child.StandardInput.Flush();
                line = ReadLine(_child.StandardOutput);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                line = null;
            }
        }

        var outcome = Interlocked.Exchange(ref state, answered);
        if (outcome == cancelled)
        {
            _broken = true;
            throw new OperationCanceledException(cancellationToken);
        }

        HostReply? reply = null;
        try
        {
            reply = line is null ? null : JsonSerializer.Deserialize<HostReply>(line, Json);
        }
        catch (JsonException)
        {
        }

        if (reply is null)
        {
            _broken = true;
            TryKill(_process);
            throw new ScriptHostStoppedException(Describe(), timedOut: outcome == late);
        }

        // A reply that arrives as the deadline passes is used; the host it came from is not.
        if (outcome == late)
            _broken = true;
        return reply;
    }

    public void Dispose()
    {
        _broken = true;
        try
        {
            _child.StandardInput.Close();
            _process.WaitForExit(500);
        }
        catch
        {
            // It may already be gone.
        }

        _job.Dispose();
        _child.Dispose();
    }

    private static string? ReadLine(StreamReader reader)
    {
        var line = new StringBuilder();
        while (true)
        {
            var next = reader.Read();
            if (next < 0)
                return null;
            if (next == '\n')
                return line.ToString();
            if (line.Length >= MaxReplyChars)
                return null;
            line.Append((char)next);
        }
    }

    private string Describe()
    {
        int? exitCode = null;
        try
        {
            // Waiting first lets the host's last error lines arrive.
            if (_child.WaitForExit(1000))
                exitCode = _process.ExitCode;
        }
        catch (InvalidOperationException)
        {
        }

        string errors;
        lock (_errors)
            errors = _errors.ToString().Trim();
        return exitCode is { } code ? Strings.Format(nameof(Strings.ScriptHostExitCodeFormat), code, errors).TrimEnd() : errors;
    }

    private void RememberError(string? line)
    {
        if (string.IsNullOrEmpty(line))
            return;
        lock (_errors)
        {
            _errors.Append(line).Append(' ');
            if (_errors.Length > 1000)
                _errors.Remove(0, _errors.Length - 1000);
        }
    }

    private static void TryKill(Process? process)
    {
        try
        {
            if (process is { HasExited: false })
                process.Kill();
        }
        catch
        {
            // It ended on its own.
        }
    }
}
