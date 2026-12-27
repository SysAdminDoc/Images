using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// V50-07: a folder to watch, the batch preset file (as saved from the Batch processor) to run on
/// each new picture, and the folder its output goes to.
/// </summary>
public sealed record WatchFolderRule(string Folder, string PresetPath, string OutputFolder)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General) { PropertyNameCaseInsensitive = true };

    public static IReadOnlyList<WatchFolderRule> ParseList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize<List<WatchFolderRule>>(json, JsonOptions)?
                .Where(rule => rule is { Folder: not null, PresetPath: not null, OutputFolder: not null })
                .ToList() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string SerializeList(IEnumerable<WatchFolderRule> rules)
        => JsonSerializer.Serialize(rules.ToList(), JsonOptions);

    /// <summary>Why the rule can't run, or null when it can. Output may never land in the watched folder.</summary>
    public string? Problem()
    {
        if (string.IsNullOrWhiteSpace(Folder) || !Directory.Exists(Folder))
            return $"The folder '{Folder}' doesn't exist.";
        if (string.IsNullOrWhiteSpace(PresetPath) || !File.Exists(PresetPath))
            return $"The preset '{PresetPath}' doesn't exist.";
        if (string.IsNullOrWhiteSpace(OutputFolder))
            return "No output folder is set.";

        var watched = Normalize(Folder);
        var output = Normalize(OutputFolder);
        if (output.Equals(watched, StringComparison.OrdinalIgnoreCase) ||
            output.StartsWith(watched + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return "The output folder can't be the watched folder or inside it.";

        try
        {
            BatchProcessorService.ParsePreset(File.ReadAllText(PresetPath));
            return null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return $"The preset '{Path.GetFileName(PresetPath)}' can't be read: {ex.Message}";
        }
    }

    internal static string Normalize(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}

public enum WatchFolderOutcome
{
    Processed,
    Failed,
    RuleOff,
}

/// <summary>What happened to one file, or to a rule that couldn't start.</summary>
public sealed record WatchFolderReport(WatchFolderOutcome Outcome, string Path, string? Detail);

/// <summary>
/// Watches folders and runs each rule's batch preset on pictures that arrive. A file is taken once
/// its size and time have held still for <c>stableFor</c> and no other program has it open for
/// writing, so a half-copied file is left alone. A ledger beside the settings records each file
/// done (by path, size and time), so a restart neither redoes work nor skips a file that was
/// interrupted: one stopped part way isn't in the ledger and runs again on the next start. A file
/// that fails is logged, recorded and skipped, and the watch goes on. A file the background policy
/// holds (a document, an archive, a held format) is skipped the same way without being read.
/// </summary>
public sealed class WatchFolderService : IDisposable
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(WatchFolderService));

    private readonly IReadOnlyList<WatchFolderRule> _rules;
    private readonly string _ledgerPath;
    private readonly BatchProcessorService _batch;
    private readonly Action<WatchFolderReport> _report;
    private readonly TimeSpan _stableFor;
    private readonly TimeSpan _pollInterval;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly ConcurrentDictionary<string, Candidate> _candidates = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _ledger = new(StringComparer.Ordinal);
    private readonly object _ledgerGate = new();
    private Task? _loop;
    private bool _disposed;

    private sealed class Candidate(WatchFolderRule rule, BatchProcessorPreset preset)
    {
        public WatchFolderRule Rule { get; } = rule;
        public BatchProcessorPreset Preset { get; } = preset;
        public long Length { get; set; } = -1;
        public DateTime LastWriteUtc { get; set; }
        public DateTime StableSinceUtc { get; set; } = DateTime.UtcNow;
    }

    public WatchFolderService(
        IReadOnlyList<WatchFolderRule> rules,
        string ledgerPath,
        BatchProcessorService batch,
        Action<WatchFolderReport> report,
        TimeSpan? stableFor = null,
        TimeSpan? pollInterval = null)
    {
        _rules = rules ?? throw new ArgumentNullException(nameof(rules));
        _ledgerPath = ledgerPath ?? throw new ArgumentNullException(nameof(ledgerPath));
        _batch = batch ?? throw new ArgumentNullException(nameof(batch));
        _report = report ?? throw new ArgumentNullException(nameof(report));
        _stableFor = stableFor ?? TimeSpan.FromSeconds(2);
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(500);
    }

    /// <summary>The rules that are being watched; the others were reported as <see cref="WatchFolderOutcome.RuleOff"/>.</summary>
    public int ActiveRuleCount => _watchers.Count;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_loop is not null)
            return;

        LoadLedger();
        foreach (var rule in _rules)
        {
            if (rule.Problem() is { } problem)
            {
                Log.LogWarning("watch-folder: {Folder} is off: {Problem}", rule.Folder, problem);
                _report(new WatchFolderReport(WatchFolderOutcome.RuleOff, rule.Folder, problem));
                continue;
            }

            var preset = BatchProcessorService.ParsePreset(File.ReadAllText(rule.PresetPath));
            Directory.CreateDirectory(rule.OutputFolder);
            var watcher = new FileSystemWatcher(rule.Folder)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Created += (_, e) => Consider(rule, preset, e.FullPath);
            watcher.Changed += (_, e) => Consider(rule, preset, e.FullPath);
            watcher.Renamed += (_, e) => Consider(rule, preset, e.FullPath);
            // An overflowed buffer drops events, so the folder is read again.
            watcher.Error += (_, _) => ConsiderExisting(rule, preset);
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
            ConsiderExisting(rule, preset);
        }

        _loop = Task.Run(() => LoopAsync(_stop.Token));
    }

    private void ConsiderExisting(WatchFolderRule rule, BatchProcessorPreset preset)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(rule.Folder))
                Consider(rule, preset, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.LogWarning(ex, "watch-folder: could not list {Folder}", rule.Folder);
        }
    }

    private void Consider(WatchFolderRule rule, BatchProcessorPreset preset, string path)
    {
        if (_stop.IsCancellationRequested || !SupportedImageFormats.IsSupported(path))
            return;
        _candidates.TryAdd(path, new Candidate(rule, preset));
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
                foreach (var (path, candidate) in _candidates)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        Check(path, candidate, cancellationToken);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
                    {
                        // One file the watch can't even look at doesn't stop the others.
                        _candidates.TryRemove(path, out _);
                        Log.LogWarning(ex, "watch-folder: could not check {Path}", path);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void Check(string path, Candidate candidate, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            _candidates.TryRemove(path, out _);
            return;
        }

        var now = DateTime.UtcNow;
        if (info.Length != candidate.Length || info.LastWriteTimeUtc != candidate.LastWriteUtc)
        {
            candidate.Length = info.Length;
            candidate.LastWriteUtc = info.LastWriteTimeUtc;
            candidate.StableSinceUtc = now;
            return;
        }

        if (now - candidate.StableSinceUtc < _stableFor)
            return;

        var key = LedgerKey(info);
        lock (_ledgerGate)
        {
            if (_ledger.Contains(key))
            {
                _candidates.TryRemove(path, out _);
                return;
            }
        }

        // A writer that still holds the file open keeps it out, however long it has been still.
        if (!IsClosedToWriters(path))
        {
            candidate.StableSinceUtc = now;
            return;
        }

        _candidates.TryRemove(path, out _);
        Process(path, key, candidate, cancellationToken);
    }

    private void Process(string path, string key, Candidate candidate, CancellationToken cancellationToken)
    {
        try
        {
            // V140-252: whatever lands in a watched folder is untrusted. A document, an archive or a
            // held format is skipped by its first bytes, whatever it's called, before anything decodes
            // it, so no Ghostscript and no held decoder runs for it.
            if (BackgroundDecodePolicy.GetHeldType(path) is { } held)
            {
                Record(key, "held");
                Log.LogWarning("watch-folder: {Path} skipped: {Type} files are never converted unasked", path, held);
                _report(new WatchFolderReport(WatchFolderOutcome.Failed, path, Strings.Format(nameof(Strings.WatchFolderHeldDetailFormat), held)));
                return;
            }

            var result = _batch.Run([path], candidate.Preset, candidate.Rule.OutputFolder, dryRun: false, cancellationToken).Items.Single();
            if (result.Success)
            {
                Record(key, "ok");
                Log.LogInformation("watch-folder: {Path} -> {Output}", path, result.FinalPath);
                _report(new WatchFolderReport(WatchFolderOutcome.Processed, path, result.FinalPath));
            }
            else
            {
                Record(key, "failed");
                Log.LogWarning("watch-folder: {Path} failed: {Error}", path, result.Error);
                _report(new WatchFolderReport(WatchFolderOutcome.Failed, path, result.Error));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped part way: not recorded, so it runs again on the next start.
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException or ImageMagick.MagickException)
        {
            Record(key, "failed");
            Log.LogWarning(ex, "watch-folder: {Path} failed", path);
            _report(new WatchFolderReport(WatchFolderOutcome.Failed, path, ex.Message));
        }
    }

    private static bool IsClosedToWriters(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static string LedgerKey(FileInfo info)
        => $"{Path.GetFullPath(info.FullName).ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";

    private void LoadLedger()
    {
        try
        {
            if (!File.Exists(_ledgerPath))
                return;
            foreach (var line in File.ReadLines(_ledgerPath))
            {
                var tab = line.IndexOf('\t');
                if (tab > 0)
                    _ledger.Add(line[..tab]);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.LogWarning(ex, "watch-folder: could not read the ledger {Path}", _ledgerPath);
        }
    }

    private void Record(string key, string outcome)
    {
        lock (_ledgerGate)
        {
            _ledger.Add(key);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_ledgerPath)!);
                File.AppendAllText(_ledgerPath, $"{key}\t{outcome}\t{DateTime.UtcNow:O}\n");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.LogWarning(ex, "watch-folder: could not write the ledger {Path}", _ledgerPath);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _stop.Cancel();
        foreach (var watcher in _watchers)
            watcher.Dispose();
        _watchers.Clear();
        // A file part way through its preset stops at the next check; one that takes longer than
        // this keeps the token, so it isn't disposed under it.
        if (_loop is null || _loop.Wait(TimeSpan.FromSeconds(10)))
            _stop.Dispose();
    }
}

/// <summary>
/// The app's one watch: started from Settings (off by default) and restarted when the list changes.
/// The main window shows each <see cref="Reported"/> outcome as a toast.
/// </summary>
public static class WatchFolderHost
{
    private static readonly object Gate = new();
    private static WatchFolderService? _current;
    private static string? _applied;

    public static event Action<WatchFolderReport>? Reported;

    /// <summary>Starts, restarts or stops the watch to match <paramref name="settings"/>.</summary>
    public static void Apply(SettingsService settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var enabled = settings.GetBool(Keys.WatchFoldersEnabled, false);
        var json = enabled ? settings.GetString(Keys.WatchFolders) ?? string.Empty : null;
        lock (Gate)
        {
            if (json == _applied)
                return;
            _current?.Dispose();
            _current = null;
            _applied = json;
            if (json is null || AppStorage.TryGetAppDirectory() is not { } root)
                return;

            var rules = WatchFolderRule.ParseList(json);
            if (rules.Count == 0)
                return;
            _current = new WatchFolderService(rules, Path.Combine(root, "watch-folders-ledger.txt"), CreateBatch(DecodeHostPool.SourceDefault), report => Reported?.Invoke(report));
            _current.Start();
        }
    }

    /// <summary>
    /// V140-252: the batch a watch runs, which reads each picture in the decode host as a background
    /// read. A build without the host reads here; held files never get this far either way.
    /// </summary>
    internal static BatchProcessorService CreateBatch(DecodeHostPool? pool)
        => new(readSource: pool is null ? null : path => pool.ReadSource(path, background: true));

    public static void Stop()
    {
        lock (Gate)
        {
            _current?.Dispose();
            _current = null;
            _applied = null;
        }
    }
}
