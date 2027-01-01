using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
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
            return Strings.Format(nameof(Strings.WatchFolderFolderMissingFormat), Folder);
        if (string.IsNullOrWhiteSpace(PresetPath) || !File.Exists(PresetPath))
            return Strings.Format(nameof(Strings.WatchFolderPresetMissingFormat), PresetPath);
        if (string.IsNullOrWhiteSpace(OutputFolder))
            return Strings.WatchFolderNoOutputFolder;

        var watched = Normalize(Folder);
        var output = Normalize(OutputFolder);
        if (output.Equals(watched, StringComparison.OrdinalIgnoreCase) ||
            output.StartsWith(watched + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return Strings.WatchFolderOutputInsideWatched;

        try
        {
            BatchProcessorService.ParsePreset(File.ReadAllText(PresetPath));
            return null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Strings.Format(nameof(Strings.WatchFolderPresetUnreadableFormat), Path.GetFileName(PresetPath), ex.Message);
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
    private readonly ConcurrentDictionary<WatchFolderRule, string> _problems = new();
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
            // V140-253: a rule that can't start (its preset went away, its output folder can't be
            // made) is turned off on its own, and the rules after it still start.
            try
            {
                StartRule(rule);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException or System.ComponentModel.Win32Exception)
            {
                TurnOff(rule, ex.Message);
            }
        }

        _loop = Task.Run(() => LoopAsync(_stop.Token));
    }

    /// <summary>Why <paramref name="rule"/> isn't being watched, or null when it is (or wasn't asked for).</summary>
    public string? ProblemFor(WatchFolderRule rule)
        => _problems.TryGetValue(rule, out var problem) ? problem : null;

    private void StartRule(WatchFolderRule rule)
    {
        if (rule.Problem() is { } problem)
        {
            TurnOff(rule, problem);
            return;
        }

        var preset = BatchProcessorService.ParsePreset(File.ReadAllText(rule.PresetPath));
        Directory.CreateDirectory(rule.OutputFolder);
        var watcher = new FileSystemWatcher(rule.Folder)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
            InternalBufferSize = 64 * 1024,
        };
        try
        {
            watcher.Created += (_, e) => Consider(rule, preset, e.FullPath);
            watcher.Changed += (_, e) => Consider(rule, preset, e.FullPath);
            watcher.Renamed += (_, e) => Consider(rule, preset, e.FullPath);
            // An overflowed buffer drops events, so the folder is read again.
            watcher.Error += (_, _) => ConsiderExisting(rule, preset);
            watcher.EnableRaisingEvents = true;
        }
        catch
        {
            watcher.Dispose();
            throw;
        }

        _watchers.Add(watcher);
        ConsiderExisting(rule, preset);
    }

    private void TurnOff(WatchFolderRule rule, string problem)
    {
        _problems[rule] = problem;
        Log.LogWarning("watch-folder: {Folder} is off: {Problem}", rule.Folder, problem);
        _report(new WatchFolderReport(WatchFolderOutcome.RuleOff, rule.Folder, problem));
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
/// The main window shows each <see cref="Reported"/> outcome as a toast. V140-253: however many
/// Images windows are open, one process runs the watch (see <see cref="WatchFolderOwner"/>), so a
/// file dropped into a watched folder is converted once.
/// </summary>
public static class WatchFolderHost
{
    private static readonly object Gate = new();
    private static WatchFolderOwner? _owner;
    private static SettingsService? _settings;
    private static WatchFolderService? _current;
    private static string? _applied;

    public static event Action<WatchFolderReport>? Reported;

    /// <summary>
    /// Starts, restarts or stops the watch to match <paramref name="settings"/>. Whichever process
    /// runs the watch reads the settings again, so a change made in any window reaches it.
    /// </summary>
    public static void Apply(SettingsService settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (AppStorage.TryGetAppDirectory() is not { } root)
            return;

        var name = WatchFolderOwner.NameFor(root);
        lock (Gate)
        {
            _settings = settings;
            // A process waits for the watch once watch folders are on; one that never turns them
            // on never waits.
            if (_owner is null && settings.GetBool(Keys.WatchFoldersEnabled, false))
                _owner = new WatchFolderOwner(name, Refresh, StopWatch);
        }

        WatchFolderOwner.SignalChanged(name);
    }

    /// <summary>Why the watch turned <paramref name="rule"/> off, when this process runs it.</summary>
    public static string? ProblemFor(WatchFolderRule rule)
        => Volatile.Read(ref _current)?.ProblemFor(rule);

    /// <summary>
    /// V140-252: the batch a watch runs, which reads each picture in the decode host as a background
    /// read. Held files never get this far.
    /// </summary>
    internal static BatchProcessorService CreateBatch(DecodeHostPool? pool)
        => new(readSource: path => BatchProcessorService.ReadWithHost(pool, path, background: true));

    /// <summary>Stops the watch and lets it go, so another open Images window takes it over.</summary>
    public static void Stop()
    {
        WatchFolderOwner? owner;
        lock (Gate)
        {
            owner = _owner;
            _owner = null;
        }

        owner?.Dispose();
        StopWatch();
    }

    // On the owner's thread: when this process takes the watch, and after each change.
    private static void Refresh()
    {
        SettingsService? settings;
        lock (Gate)
            settings = _settings;
        if (settings is null)
            return;

        var enabled = settings.GetBool(Keys.WatchFoldersEnabled, false);
        var json = enabled ? settings.GetString(Keys.WatchFolders) ?? string.Empty : null;
        lock (Gate)
        {
            if (json == _applied)
                return;
            _current?.Dispose();
            Volatile.Write(ref _current, null);
            _applied = json;
            if (json is null || AppStorage.TryGetAppDirectory() is not { } root)
                return;

            var rules = WatchFolderRule.ParseList(json);
            if (rules.Count == 0)
                return;
            var watch = new WatchFolderService(rules, Path.Combine(root, "watch-folders-ledger.txt"), CreateBatch(DecodeHostPool.SourceDefault), report => Reported?.Invoke(report));
            watch.Start();
            Volatile.Write(ref _current, watch);
        }
    }

    private static void StopWatch()
    {
        lock (Gate)
        {
            _current?.Dispose();
            Volatile.Write(ref _current, null);
            _applied = null;
        }
    }
}

/// <summary>
/// V140-253: makes one Images process the watch's owner. Every process with watch folders on waits
/// for a mutex named for its data folder; the one holding it runs the watch, and when that process
/// ends (or crashes) the next one takes over. A change made in any process sets a named event that
/// wakes the owner, which reads the settings again.
/// </summary>
internal sealed class WatchFolderOwner : IDisposable
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(WatchFolderOwner));

    private readonly string _name;
    private readonly Action _refresh;
    private readonly Action _release;
    private readonly ManualResetEvent _stop = new(false);
    private readonly EventWaitHandle _changed;
    private readonly Thread _thread;
    private volatile bool _owns;
    private bool _disposed;

    /// <param name="name">The mutex's name, from <see cref="NameFor"/>.</param>
    /// <param name="refresh">Starts or restarts the watch; called when this process takes it and after each change.</param>
    /// <param name="release">Stops the watch; called before this process lets it go.</param>
    internal WatchFolderOwner(string name, Action refresh, Action release)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _name = name;
        _refresh = refresh ?? throw new ArgumentNullException(nameof(refresh));
        _release = release ?? throw new ArgumentNullException(nameof(release));
        _changed = new EventWaitHandle(false, EventResetMode.AutoReset, ChangedName(name));
        // A mutex belongs to the thread that took it, so one thread takes it, runs the watch and lets it go.
        _thread = new Thread(Run) { IsBackground = true, Name = "Watch folder owner" };
        _thread.Start();
    }

    /// <summary>Whether this process runs the watch now.</summary>
    internal bool Owns => _owns;

    /// <summary>The mutex name for the data folder <paramref name="root"/>: windows that share settings share the watch.</summary>
    internal static string NameFor(string root)
    {
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant();
        return @"Local\Images.WatchFolders." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)), 0, 16);
    }

    /// <summary>Wakes whichever process owns the watch <paramref name="name"/>, so it reads the settings again.</summary>
    internal static void SignalChanged(string name)
    {
        using var changed = new EventWaitHandle(false, EventResetMode.AutoReset, ChangedName(name));
        changed.Set();
    }

    private static string ChangedName(string name) => name + ".Changed";

    private void Run()
    {
        try
        {
            using var mutex = new Mutex(false, _name);
            if (!Take(mutex))
                return;
            try
            {
                _owns = true;
                Log.LogInformation("watch-folder: this process runs the watch");
                // The settings are read now, so a change signalled before this point is already in.
                _changed.Reset();
                while (!_stop.WaitOne(0))
                {
                    Refresh();
                    WaitHandle.WaitAny([_stop, _changed]);
                }
            }
            finally
            {
                _owns = false;
                try
                {
                    _release();
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
            }
        }
        catch (Exception ex)
        {
            // The thread's root: a failure leaves the watch off and logged, and the app running.
            Log.LogError(ex, "watch-folder: the watch owner stopped");
        }
    }

    // Waits until the watch is free or this owner is disposed; true when the watch is this process's.
    private bool Take(Mutex mutex)
    {
        try
        {
            return WaitHandle.WaitAny([_stop, mutex]) == 1;
        }
        catch (AbandonedMutexException)
        {
            // The last owner ended without letting go, so it crashed; the mutex is this thread's now.
            Log.LogWarning("watch-folder: the process that ran the watch ended without stopping it; taking over");
            return true;
        }
    }

    private void Refresh()
    {
        try
        {
            _refresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            // The watch stays this process's, and the next change tries again.
            Log.LogError(ex, "watch-folder: could not start the watch");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _stop.Set();
        // The watch stops at its next check; one that takes longer keeps its handles.
        if (_thread.Join(TimeSpan.FromSeconds(15)))
        {
            _stop.Dispose();
            _changed.Dispose();
        }
    }
}
