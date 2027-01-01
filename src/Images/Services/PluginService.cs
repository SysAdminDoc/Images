using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public enum PluginState
{
    Off,
    On,
    ChangedSinceEnabled,
    Unusable,
}

public enum PluginProblem
{
    None,
    Manifest,
    UnsupportedKind,
    Executable,
    Links,
    TooLarge,
    Unreadable,
    ScriptLink,
    ScriptTooLarge,
}

public sealed record PluginManifest(
    string Id,
    string Name,
    string Version,
    string Kind,
    string Executable,
    string Description,
    int TimeoutSeconds,
    int MemoryLimitMegabytes);

public sealed record PluginInfo(
    string Id,
    string Folder,
    PluginManifest? Manifest,
    PluginState State,
    PluginProblem Problem,
    string? ProblemDetail,
    string? Sha256)
{
    public string DisplayName => Manifest?.Name ?? Id;
}

/// <summary>An export action the user turned on, as the viewer's menu lists it.</summary>
public sealed record PluginMenuItem(string Id, string Name)
{
    public override string ToString() => Name;
}

public enum PluginRunOutcome
{
    Succeeded,
    SourceMissing,
    NotEnabled,
    TurnedOffBecauseChanged,
    Unusable,
    CouldNotStart,
    TimedOut,
    OutputLimitExceeded,
    Failed,
    CouldNotSave,
}

public sealed record PluginRunResult(
    PluginRunOutcome Outcome,
    IReadOnlyList<string> SavedFiles,
    string? Message = null,
    int? ExitCode = null,
    PluginProblem Problem = PluginProblem.None,
    string? ProblemDetail = null,
    int TimeoutSeconds = 0)
{
    /// <summary>Names of files the program made that weren't saved: the wrong type, or past the count or size cap.</summary>
    public IReadOnlyList<string> Refused { get; init; } = [];
}

/// <summary>
/// Finds plugins under <c>%LOCALAPPDATA%\Images\plugins</c>, turns them on and off, and runs
/// external export actions. A plugin is a folder holding <c>plugin.json</c> and a program.
/// Turning one on pins the SHA-256 of every file in its folder; a later change turns it off. A
/// run hashes the folder again while holding its files open against writes, gives the program a
/// copy of the picture in a fresh folder, and runs it in a job object (memory cap, no child
/// processes) under the manifest's time limit. See "Plugin Boundary" in
/// docs/integration-policy.md.
/// </summary>
public sealed partial class PluginService
{
    public const string ManifestFileName = "plugin.json";
    public const string ExportActionKind = "export-action";
    public const int DefaultTimeoutSeconds = 60;
    public const int MaxTimeoutSeconds = 600;
    public const int DefaultMemoryLimitMegabytes = 1024;
    public const int MinMemoryLimitMegabytes = 64;
    public const int MaxMemoryLimitMegabytes = 4096;
    public const int MaxFiles = 256;
    public const long MaxTotalBytes = 256L * 1024 * 1024;
    public const int MaxOutputFiles = 32;
    public const long MaxOutputBytes = 1024L * 1024 * 1024;

    /// <summary>
    /// What a run may leave beside the picture: pictures Images opens, sidecars and plain text.
    /// Shortcuts, programs and anything else Explorer would act on stay in the run folder and go with it.
    /// </summary>
    internal static readonly IReadOnlySet<string> OutputExtensions = new HashSet<string>(
        DirectoryNavigator.SupportedExtensions.Concat([".xmp", ".json", ".txt", ".csv"]),
        StringComparer.OrdinalIgnoreCase);

    // Every run shares the container's identity, so runs take turns: a run can't see another's folder.
    private static readonly SemaphoreSlim RunGate = new(1, 1);

    private const int MaxPlugins = 64;
    private const int ManifestLimitBytes = 64 * 1024;
    private const int OutputLimitBytes = 64 * 1024;
    private const int MessageLimitChars = 200;

    private static readonly string[] KnownKinds =
        ["reader", "metadata-extractor", ExportActionKind, "batch-action", "library-panel"];

    private static readonly JsonSerializerOptions PinJson = new(JsonSerializerDefaults.Web);
    private static readonly object PinLock = new();
    private static int _runFolderSwept;

    private readonly SettingsService _settings;
    private readonly Func<string?> _getPluginRoot;
    private readonly Func<string?> _getRunRoot;
    private readonly ILogger _log = Log.For<PluginService>();

    public PluginService(SettingsService settings, string? pluginRoot = null, string? runRoot = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _getPluginRoot = pluginRoot is null ? () => AppDataPath("plugins") : () => pluginRoot;
        _getRunRoot = runRoot is null ? () => AppDataPath("plugin-runs") : () => runRoot;
    }

    /// <summary>Raised with the program's process id once it is in its job. For tests.</summary>
    internal event Action<int>? ProcessStarted;

    /// <summary>Where plugin folders go. Not created until the user asks to open it.</summary>
    public string? PluginRoot => _getPluginRoot();

    public IReadOnlyList<PluginInfo> Discover()
    {
        var root = PluginRoot;
        if (root is null || !Directory.Exists(root))
            return [];

        DirectoryInfo[] folders;
        try
        {
            folders = new DirectoryInfo(root).EnumerateDirectories()
                .OrderBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxPlugins)
                .ToArray();
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            _log.LogWarning(ex, "Could not list the plugins folder.");
            return [];
        }

        var plugins = new List<PluginInfo>(folders.Length);
        foreach (var folder in folders)
        {
            using var files = PluginFiles.Read(folder.FullName, keepLocked: false);
            plugins.Add(Evaluate(folder.FullName, files));
        }

        return plugins;
    }

    /// <summary>
    /// Turns a plugin on, pinning the SHA-256 of its files as they are now, or off. A plugin that
    /// can't run stays off.
    /// </summary>
    public PluginInfo SetEnabled(string id, bool enabled)
    {
        var folder = FolderFor(id) ?? throw new DirectoryNotFoundException(Strings.Format(nameof(Strings.PluginNotFoundByNameFormat), id));
        using var files = PluginFiles.Read(folder, keepLocked: false);
        lock (PinLock)
        {
            var pins = ReadPins();
            pins.Remove(id);
            if (enabled && files.Problem == PluginProblem.None)
            {
                var manifest = ParseManifest(files.Manifest, id, files.RelativePaths, out var problem, out _);
                if (manifest is not null && problem == PluginProblem.None)
                    pins[id] = new PluginPin(files.Sha256!, manifest.Name, Changed: false);
            }

            WritePins(pins);
        }

        return Evaluate(folder, files);
    }

    /// <summary>The export actions that are on, read from settings without touching their files.</summary>
    public IReadOnlyList<PluginMenuItem> EnabledExportActions()
    {
        Dictionary<string, PluginPin> pins;
        lock (PinLock)
            pins = ReadPins();

        return pins
            .Where(pin => !pin.Value.Changed && FolderFor(pin.Key) is not null)
            .Select(pin => new PluginMenuItem(pin.Key, pin.Value.Name))
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    /// <summary>Runs an export action on a copy of <paramref name="sourcePath"/>, off the calling thread.</summary>
    public Task<PluginRunResult> RunExportActionAsync(string id, string sourcePath, CancellationToken cancellationToken = default)
        => Task.Run(() => RunExportAction(id, sourcePath, cancellationToken), cancellationToken);

    private PluginRunResult RunExportAction(string id, string sourcePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return new PluginRunResult(PluginRunOutcome.SourceMissing, []);

        var folder = FolderFor(id);
        if (folder is null)
            return new PluginRunResult(PluginRunOutcome.Unusable, [], Problem: PluginProblem.Manifest);

        // Held open against writes and renames from the hash until the program has ended, so the
        // program that runs is the one that was hashed.
        using var files = PluginFiles.Read(folder, keepLocked: true);
        var plugin = Evaluate(folder, files);
        switch (plugin.State)
        {
            case PluginState.ChangedSinceEnabled:
                return new PluginRunResult(PluginRunOutcome.TurnedOffBecauseChanged, []);
            case PluginState.Off:
                return new PluginRunResult(PluginRunOutcome.NotEnabled, []);
            case PluginState.Unusable:
                return new PluginRunResult(PluginRunOutcome.Unusable, [], Problem: plugin.Problem, ProblemDetail: plugin.ProblemDetail);
        }

        var manifest = plugin.Manifest!;
        cancellationToken.ThrowIfCancellationRequested();
        var runRoot = _getRunRoot();
        if (runRoot is null)
            return new PluginRunResult(PluginRunOutcome.CouldNotStart, [], Strings.PluginRunNoWorkFolder);

        RunGate.Wait(cancellationToken);
        try
        {
            return RunInFolder(id, sourcePath, folder, manifest, runRoot);
        }
        finally
        {
            RunGate.Release();
        }
    }

    private PluginRunResult RunInFolder(string id, string sourcePath, string folder, PluginManifest manifest, string runRoot)
    {
        SweepOldRuns(runRoot);
        var run = Path.Combine(runRoot, Guid.NewGuid().ToString("N"));
        try
        {
            var input = Directory.CreateDirectory(Path.Combine(run, "input")).FullName;
            var output = Directory.CreateDirectory(Path.Combine(run, "output")).FullName;
            var temp = Directory.CreateDirectory(Path.Combine(run, "temp")).FullName;
            var copy = Path.Combine(input, Path.GetFileName(sourcePath));
            File.Copy(sourcePath, copy);

            var start = new ProcessStartInfo(Path.Combine(folder, manifest.Executable))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = run,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var argument in new[] { "export", "--input", copy, "--output", output })
                start.ArgumentList.Add(argument);
            start.Environment["TEMP"] = temp;
            start.Environment["TMP"] = temp;

            BoundedProcessResult result;
            var sandbox = OfflineSandbox.ForPlugin(id);
            using (var job = ChildProcessJob.Create(manifest.MemoryLimitMegabytes * 1024L * 1024L, sandbox))
            {
                try
                {
                    // The program runs offline in its own AppContainer, which reaches only what is opened
                    // to it: its own folder to read and run, and this run's folder to write in. Older
                    // versions opened the whole runs folder, so that entry is taken back first.
                    sandbox.Allow(folder, FileSystemRights.ReadAndExecute);
                    sandbox.Revoke(runRoot);
                    sandbox.Allow(run, FileSystemRights.Modify);
                    result = BoundedProcessRunner.Run(
                        start,
                        manifest.TimeoutSeconds * 1000,
                        OutputLimitBytes,
                        OutputLimitBytes,
                        process => ProcessStarted?.Invoke(process.Id),
                        job);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    _log.LogWarning(ex, "Plugin {Plugin} could not start.", id);
                    return new PluginRunResult(PluginRunOutcome.CouldNotStart, [], ex.Message);
                }
            }

            _log.LogInformation("Plugin {Plugin} ended: {Status}, exit code {ExitCode}.", id, result.Status, result.ExitCode);
            switch (result.Status)
            {
                case BoundedProcessStatus.TimedOut:
                    return new PluginRunResult(PluginRunOutcome.TimedOut, [], TimeoutSeconds: manifest.TimeoutSeconds);
                case BoundedProcessStatus.OutputLimitExceeded:
                    return new PluginRunResult(PluginRunOutcome.OutputLimitExceeded, []);
                case BoundedProcessStatus.StartFailed:
                    return new PluginRunResult(PluginRunOutcome.CouldNotStart, []);
            }

            if (result.ExitCode != 0)
                return new PluginRunResult(PluginRunOutcome.Failed, [], LastLine(result.StandardError), result.ExitCode);

            try
            {
                var (saved, refused) = MoveOutputs(output, Path.GetDirectoryName(Path.GetFullPath(sourcePath))!);
                if (refused.Count > 0)
                    _log.LogWarning("Plugin {Plugin} made files that weren't saved: {Files}", id, string.Join(", ", refused));
                return new PluginRunResult(PluginRunOutcome.Succeeded, saved, LastLine(result.StandardOutput), 0) { Refused = refused };
            }
            catch (Exception ex) when (IsFileFailure(ex))
            {
                _log.LogWarning(ex, "Could not save what plugin {Plugin} made.", id);
                return new PluginRunResult(PluginRunOutcome.CouldNotSave, [], ex.Message, 0);
            }
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            _log.LogWarning(ex, "Could not prepare a run of plugin {Plugin}.", id);
            return new PluginRunResult(PluginRunOutcome.CouldNotStart, [], ex.Message);
        }
        finally
        {
            TryDeleteDirectory(run);
        }
    }

    /// <summary>What a run did, in a sentence for a toast.</summary>
    public static string Describe(string name, PluginRunResult result)
    {
        var text = DescribeOutcome(name, result);
        return result.Refused.Count == 0
            ? text
            : text + " " + Strings.Format(
                nameof(Strings.PluginRunRefusedFormat),
                string.Join(", ", result.Refused),
                MaxOutputFiles,
                MaxOutputBytes / (1024 * 1024));
    }

    private static string DescribeOutcome(string name, PluginRunResult result) => result.Outcome switch
    {
        PluginRunOutcome.Succeeded when result.SavedFiles.Count > 0 => Strings.Format(
            nameof(Strings.PluginRunSavedFormat),
            name,
            string.Join(", ", result.SavedFiles.Select(Path.GetFileName))),
        PluginRunOutcome.Succeeded => Strings.Format(nameof(Strings.PluginRunFinishedFormat), name, result.Message ?? "").Trim(),
        PluginRunOutcome.SourceMissing => Strings.Format(nameof(Strings.PluginRunSourceMissingFormat), name),
        PluginRunOutcome.NotEnabled => Strings.Format(nameof(Strings.PluginRunNotEnabledFormat), name),
        PluginRunOutcome.TurnedOffBecauseChanged => Strings.Format(nameof(Strings.PluginRunTurnedOffFormat), name),
        PluginRunOutcome.Unusable => Strings.Format(nameof(Strings.PluginRunUnusableFormat), name, DescribeProblem(result.Problem, result.ProblemDetail)),
        PluginRunOutcome.TimedOut => Strings.Format(nameof(Strings.PluginRunTimedOutFormat), name, result.TimeoutSeconds),
        PluginRunOutcome.OutputLimitExceeded => Strings.Format(nameof(Strings.PluginRunOutputLimitFormat), name),
        PluginRunOutcome.Failed => Strings.Format(nameof(Strings.PluginRunFailedFormat), name, result.ExitCode ?? -1, result.Message ?? "").Trim(),
        PluginRunOutcome.CouldNotSave => Strings.Format(nameof(Strings.PluginRunCouldNotSaveFormat), name, result.Message ?? "").Trim(),
        _ => Strings.Format(nameof(Strings.PluginRunCouldNotStartFormat), name, result.Message ?? "").Trim(),
    };

    public static string DescribeProblem(PluginProblem problem, string? detail) => problem switch
    {
        PluginProblem.UnsupportedKind => Strings.Format(nameof(Strings.PluginProblemUnsupportedKindFormat), detail ?? ""),
        PluginProblem.Executable => Strings.PluginProblemExecutable,
        PluginProblem.Links => Strings.PluginProblemLinks,
        PluginProblem.TooLarge => Strings.Format(nameof(Strings.PluginProblemTooLargeFormat), MaxFiles, MaxTotalBytes / (1024 * 1024)),
        PluginProblem.Unreadable => Strings.PluginProblemUnreadable,
        PluginProblem.ScriptLink => Strings.PluginProblemScriptLink,
        PluginProblem.ScriptTooLarge => Strings.Format(nameof(Strings.PluginProblemScriptTooLargeFormat), ScriptActionService.MaxScriptBytes / 1024),
        _ => Strings.PluginProblemManifest,
    };

    private PluginInfo Evaluate(string folder, PluginFiles files)
    {
        var id = Path.GetFileName(folder);
        PluginPin? pin;
        lock (PinLock)
        {
            var pins = ReadPins();
            pins.TryGetValue(id, out pin);
            // Links or too many files can only appear after the pin was taken, so they count as a change.
            var changed = pin is { Changed: false } && (files.Sha256 is null
                ? files.Problem is PluginProblem.Links or PluginProblem.TooLarge
                : !string.Equals(pin.Sha256, files.Sha256, StringComparison.OrdinalIgnoreCase));
            if (changed)
            {
                pin = pin! with { Changed = true };
                pins[id] = pin;
                WritePins(pins);
                _log.LogWarning("Plugin {Plugin} was turned off: its files changed after it was turned on.", id);
            }
        }

        var problem = files.Problem;
        string? detail = null;
        PluginManifest? manifest = null;
        if (problem == PluginProblem.None)
            manifest = ParseManifest(files.Manifest, id, files.RelativePaths, out problem, out detail);

        var state = pin switch
        {
            { Changed: true } => PluginState.ChangedSinceEnabled,
            _ when problem != PluginProblem.None => PluginState.Unusable,
            not null => PluginState.On,
            _ => PluginState.Off,
        };
        return new PluginInfo(id, folder, manifest, state, problem, detail, files.Sha256);
    }

    internal static PluginManifest? ParseManifest(
        byte[]? json,
        string folderName,
        IReadOnlyCollection<string> relativePaths,
        out PluginProblem problem,
        out string? detail)
    {
        problem = PluginProblem.Manifest;
        detail = null;
        if (json is null)
            return null;

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var id = Text(root, "id");
            var name = Text(root, "name");
            var kind = Text(root, "kind");
            if (id is null || !IdPattern().IsMatch(id) || !string.Equals(id, folderName, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(name) || name.Length > 80 || kind is null || !KnownKinds.Contains(kind))
                return null;

            var version = Text(root, "version") ?? "";
            var description = Text(root, "description") ?? "";
            if (version.Length > 32 || description.Length > 400)
                return null;

            var executable = Text(root, "executable");
            var manifest = new PluginManifest(
                id,
                name.Trim(),
                version.Trim(),
                kind,
                executable ?? "",
                description.Trim(),
                Math.Clamp(Number(root, "timeoutSeconds") ?? DefaultTimeoutSeconds, 1, MaxTimeoutSeconds),
                Math.Clamp(Number(root, "memoryLimitMegabytes") ?? DefaultMemoryLimitMegabytes, MinMemoryLimitMegabytes, MaxMemoryLimitMegabytes));

            if (kind != ExportActionKind)
            {
                problem = PluginProblem.UnsupportedKind;
                detail = kind;
                return manifest;
            }

            if (!IsSafeExecutable(executable, relativePaths))
            {
                problem = PluginProblem.Executable;
                return manifest;
            }

            problem = PluginProblem.None;
            return manifest;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsSafeExecutable(string? executable, IReadOnlyCollection<string> relativePaths)
    {
        if (string.IsNullOrWhiteSpace(executable) || Path.IsPathRooted(executable) ||
            executable.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || executable.Contains(':') ||
            !string.Equals(Path.GetExtension(executable), ".exe", StringComparison.OrdinalIgnoreCase))
            return false;

        var normalized = executable.Replace('\\', '/');
        return !normalized.Split('/').Any(segment => segment is "" or "." or "..") &&
               relativePaths.Contains(normalized, StringComparer.OrdinalIgnoreCase);
    }

    private static string? Text(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Number(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    private string? FolderFor(string id)
    {
        var root = PluginRoot;
        if (root is null || string.IsNullOrWhiteSpace(id) || !IdPattern().IsMatch(id))
            return null;

        var folder = Path.Combine(root, id);
        return Directory.Exists(folder) ? folder : null;
    }

    private Dictionary<string, PluginPin> ReadPins()
    {
        var json = _settings.GetString(Keys.EnabledPlugins);
        if (string.IsNullOrWhiteSpace(json))
            return new Dictionary<string, PluginPin>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var pins = JsonSerializer.Deserialize<Dictionary<string, PluginPin>>(json, PinJson);
            return new Dictionary<string, PluginPin>(
                (pins ?? []).Where(pin => pin.Value is { Sha256.Length: 64 } && IdPattern().IsMatch(pin.Key)),
                StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new Dictionary<string, PluginPin>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void WritePins(Dictionary<string, PluginPin> pins)
        => _settings.SetString(Keys.EnabledPlugins, JsonSerializer.Serialize(pins, PinJson));

    private static (IReadOnlyList<string> Saved, IReadOnlyList<string> Refused) MoveOutputs(string output, string destination)
    {
        var saved = new List<string>();
        var refused = new List<string>();
        long total = 0;
        foreach (var file in new DirectoryInfo(output).EnumerateFiles().OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase))
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                !OutputExtensions.Contains(file.Extension) ||
                saved.Count >= MaxOutputFiles ||
                total + file.Length > MaxOutputBytes)
            {
                refused.Add(file.Name);
                continue;
            }

            total += file.Length;
            saved.Add(MoveWithoutOverwriting(file, destination));
        }

        return (saved, refused);
    }

    private static string MoveWithoutOverwriting(FileInfo file, string destination)
    {
        var stem = Path.GetFileNameWithoutExtension(file.Name);
        var extension = Path.GetExtension(file.Name);
        for (var attempt = 1; ; attempt++)
        {
            var target = Path.Combine(destination, attempt == 1 ? file.Name : $"{stem} ({attempt}){extension}");
            if (File.Exists(target) || Directory.Exists(target))
                continue;
            try
            {
                // A copy, not a move: a moved file would keep the run folder's access list, which lets
                // the offline sandbox in; the copy takes its new folder's.
                file.CopyTo(target, overwrite: false);
                file.Delete();
                return target;
            }
            catch (IOException) when (File.Exists(target) && attempt < 1000)
            {
                // Another program took the name first.
            }
        }
    }

    private static string LastLine(string text)
    {
        var line = text.Split('\n').Select(part => part.Trim()).LastOrDefault(part => part.Length > 0) ?? "";
        line = new string(line.Where(character => !char.IsControl(character)).ToArray());
        return line.Length <= MessageLimitChars ? line : line[..MessageLimitChars] + "…";
    }

    // A program that was ended can leave its run folder behind if a file in it was still open.
    private static void SweepOldRuns(string runRoot)
    {
        if (Interlocked.Exchange(ref _runFolderSwept, 1) != 0 || !Directory.Exists(runRoot))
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
        catch (Exception ex) when (IsFileFailure(ex))
        {
            // The next start tries again.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            // Swept on a later start.
        }
    }

    private static string? AppDataPath(string name)
        => AppStorage.TryGetAppDirectory() is { } root ? Path.Combine(root, name) : null;

    private static bool IsFileFailure(Exception ex)
        => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or ArgumentException;

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    private sealed record PluginPin(string Sha256, string Name, bool Changed);

    /// <summary>
    /// The SHA-256 of every file in a plugin's folder, optionally holding them open so nothing can
    /// write, rename or delete them until it is disposed.
    /// </summary>
    private sealed class PluginFiles : IDisposable
    {
        private readonly List<FileStream> _locks = [];

        private PluginFiles()
        {
        }

        public string? Sha256 { get; private set; }

        public byte[]? Manifest { get; private set; }

        public IReadOnlyCollection<string> RelativePaths { get; private set; } = [];

        public PluginProblem Problem { get; private set; }

        public static PluginFiles Read(string folder, bool keepLocked)
        {
            var files = new PluginFiles();
            try
            {
                files.Hash(folder, keepLocked);
            }
            catch (Exception ex) when (IsFileFailure(ex))
            {
                files.Fail(PluginProblem.Unreadable);
            }

            if (!keepLocked)
                files.ReleaseLocks();
            return files;
        }

        public void Dispose() => ReleaseLocks();

        private void Hash(string folder, bool keepLocked)
        {
            var root = new DirectoryInfo(folder);
            if ((root.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                Fail(PluginProblem.Links);
                return;
            }

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = 0,
                IgnoreInaccessible = false,
                ReturnSpecialDirectories = false,
            };
            var entries = new List<(string Relative, FileInfo File)>();
            long total = 0;
            foreach (var entry in root.EnumerateFileSystemInfos("*", options))
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    Fail(PluginProblem.Links);
                    return;
                }

                if (entry is not FileInfo file)
                    continue;

                total += file.Length;
                entries.Add((Path.GetRelativePath(folder, file.FullName).Replace('\\', '/'), file));
                if (entries.Count > MaxFiles || total > MaxTotalBytes)
                {
                    Fail(PluginProblem.TooLarge);
                    return;
                }
            }

            entries.Sort((left, right) => string.CompareOrdinal(left.Relative.ToUpperInvariant(), right.Relative.ToUpperInvariant()));
            var list = new StringBuilder();
            foreach (var (relative, file) in entries)
            {
                var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (keepLocked)
                    _locks.Add(stream);
                try
                {
                    if (string.Equals(relative, ManifestFileName, StringComparison.OrdinalIgnoreCase) && stream.Length <= ManifestLimitBytes)
                    {
                        var bytes = new byte[stream.Length];
                        stream.ReadExactly(bytes);
                        Manifest = bytes;
                        list.Append(Convert.ToHexString(SHA256.HashData(bytes)));
                    }
                    else
                    {
                        list.Append(Convert.ToHexString(SHA256.HashData(stream)));
                    }
                }
                finally
                {
                    if (!keepLocked)
                        stream.Dispose();
                }

                list.Append("  ").Append(relative).Append('\n');
            }

            RelativePaths = entries.Select(entry => entry.Relative).ToArray();
            Sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(list.ToString())));
        }

        private void Fail(PluginProblem problem)
        {
            Problem = problem;
            Sha256 = null;
            Manifest = null;
            RelativePaths = [];
            ReleaseLocks();
        }

        private void ReleaseLocks()
        {
            foreach (var stream in _locks)
                stream.Dispose();
            _locks.Clear();
        }
    }
}
