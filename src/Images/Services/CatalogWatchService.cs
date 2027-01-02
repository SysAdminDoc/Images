using System.IO;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// Keeps registered catalog folders fresh without owning any UI. A full scan runs at startup and
/// FileSystemWatcher events are debounced into one rebuild. A light poll reads the folder list
/// and asks whether each folder is there: it scans only when a folder went away or came back,
/// another process added one, or an earlier scan failed. Offline roots stay registered and their
/// cached rows are kept.
/// </summary>
public sealed class CatalogWatchService : IDisposable
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(CatalogWatchService));
    private readonly CatalogService _catalog;
    private readonly TimeSpan _debounce;
    private readonly TimeSpan _rootPollInterval;
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly object _watcherGate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Dictionary<string, bool> _rootOnline = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _debounceCancellation;
    // 1 while a refresh after a folder change waits for a running scan to finish.
    private int _refreshWaiting;
    private volatile bool _rescanOwed;
    private int _refreshCount;
    private Task? _monitorTask;
    private bool _started;
    private bool _disposed;

    public CatalogWatchService()
        : this(new CatalogService(), TimeSpan.FromMilliseconds(750), TimeSpan.FromSeconds(30))
    {
    }

    internal CatalogWatchService(CatalogService catalog, TimeSpan debounce, TimeSpan rootPollInterval)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _debounce = debounce;
        _rootPollInterval = rootPollInterval;
    }

    /// <summary>How many scans have finished since this service started.</summary>
    internal int RefreshCount => Volatile.Read(ref _refreshCount);

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started)
            return;

        _started = true;
        CatalogService.RootRegistryChanged += CatalogRootRegistryChanged;
        try
        {
            await RefreshNowAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // One scan that fails must not leave the library unwatched for the whole session.
            Log.LogWarning(ex, "The first catalog scan failed; folder watching starts anyway");
            _rescanOwed = true;
            if (!_shutdown.IsCancellationRequested && _catalog.IsAvailable)
                ConfigureWatchers(_catalog.GetRoots(), offlineAtScan: null);
        }

        _monitorTask = BackgroundTaskTracker.Queue("catalog-root-monitor", MonitorRootsAsync, _shutdown.Token);
    }

    /// <param name="started">Runs once this refresh has the scan to itself.</param>
    internal async Task<CatalogRebuildResult?> RefreshNowAsync(CancellationToken cancellationToken = default, Action? started = null)
    {
        if (!_catalog.IsAvailable && !(_catalog.IsInUse && _catalog.Reopen()))
            return null;

        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            started?.Invoke();
            var roots = _catalog.GetRoots();
            var result = await Task.Run(
                () => _catalog.Rebuild(roots.Select(root => root.RootPath), cancellationToken),
                cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _refreshCount);
            _rescanOwed = false;
            if (!_shutdown.IsCancellationRequested)
                ConfigureWatchers(_catalog.GetRoots(), result.OfflineRoots);
            Log.LogInformation(
                "Catalog refresh completed: {IndexedCount} assets, {OfflineCount} offline roots, {LeftInCloud} online-only files left in the cloud, {Unreadable} folders that couldn't be listed",
                result.IndexedCount,
                result.OfflineRoots.Count,
                result.LeftInCloudCount,
                result.UnreadableFolderCount);
            return result;
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private async Task MonitorRootsAsync()
    {
        using var timer = new PeriodicTimer(_rootPollInterval);
        while (await timer.WaitForNextTickAsync(_shutdown.Token).ConfigureAwait(false))
        {
            try
            {
                // The watchers report what changes inside a folder. A tick only has to notice a
                // folder that went away or came back, one another process added, or a scan that
                // is still owed. With none of those it reads the folder list and writes nothing,
                // so a big library or a NAS gets to rest.
                if (_catalog.IsAvailable && !_rescanOwed && !RootsChanged())
                    continue;

                await RefreshNowAsync(_shutdown.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The next tick tries again. Ending the loop here would stop the library from
                // updating until the app restarts, with only a log line to show for it.
                _rescanOwed = true;
                Log.LogWarning(ex, "A catalog refresh failed; the next tick tries again");
            }
        }
    }

    // True when the folder list, or which of its folders answer, differs from the last scan.
    private bool RootsChanged()
    {
        var roots = _catalog.GetRoots();
        Dictionary<string, bool> known;
        lock (_watcherGate)
            known = new Dictionary<string, bool>(_rootOnline, StringComparer.OrdinalIgnoreCase);

        return roots.Count != known.Count
            || roots.Any(root => !known.TryGetValue(root.RootPath, out var wasOnline) || wasOnline != root.IsOnline);
    }

    /// <param name="offlineAtScan">The folders the scan found offline, or null when no scan finished.</param>
    private void ConfigureWatchers(IReadOnlyList<CatalogRootRecord> roots, IReadOnlyList<string>? offlineAtScan)
    {
        var offline = offlineAtScan is null ? null : new HashSet<string>(offlineAtScan, StringComparer.OrdinalIgnoreCase);
        lock (_watcherGate)
        {
            foreach (var watcher in _watchers)
                watcher.Dispose();
            _watchers.Clear();

            // What the scan saw, not what is true a moment later: a folder that came back in
            // between then differs from this record, and the next tick scans it.
            _rootOnline.Clear();
            foreach (var root in roots)
                _rootOnline[root.RootPath] = offline is null ? root.IsOnline : !offline.Contains(root.RootPath);

            foreach (var root in roots.Where(root => root.IsOnline && Directory.Exists(root.RootPath)))
            {
                try
                {
                    var watcher = new FileSystemWatcher(root.RootPath)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                        EnableRaisingEvents = false
                    };
                    watcher.Created += CatalogChanged;
                    watcher.Changed += CatalogChanged;
                    watcher.Deleted += CatalogChanged;
                    watcher.Renamed += CatalogChanged;
                    watcher.Error += CatalogWatcherError;
                    watcher.EnableRaisingEvents = true;
                    _watchers.Add(watcher);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    // Nothing reports this folder's changes, so the ticks keep scanning for it.
                    _rescanOwed = true;
                    Log.LogWarning(ex, "Could not watch catalog root {Root}", root.RootPath);
                }
            }
        }
    }

    private void CatalogChanged(object sender, FileSystemEventArgs e)
    {
        // Images' own swap files (SidecarWriter's temp copy and the backup AtomicFileReplace
        // deletes) come and go with every write it makes; they are never photos or folders.
        var name = Path.GetFileName(e.FullPath);
        if (name.EndsWith(".images-tmp", StringComparison.OrdinalIgnoreCase) ||
            (name.StartsWith(".images-replace-", StringComparison.Ordinal) && name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)))
            return;

        // V140-381: a sidecar another program changed reaches the catalog now, not at the next
        // launch; the scan re-reads only the photos whose sidecar time moved. Images' own writes
        // are already in the catalog (RefreshSidecar), so they don't start a scan.
        if (e.ChangeType != WatcherChangeTypes.Deleted &&
            string.Equals(Path.GetExtension(e.FullPath), ".xmp", StringComparison.OrdinalIgnoreCase))
        {
            if (!SidecarWriter.IsOwnWrite(e.FullPath))
                ScheduleRefresh();
            return;
        }

        var renamedSupportedSource = e is RenamedEventArgs renamed && SupportedImageFormats.IsSupported(renamed.OldFullPath);
        if (e.ChangeType != WatcherChangeTypes.Deleted &&
            !SupportedImageFormats.IsSupported(e.FullPath) &&
            !Directory.Exists(e.FullPath) &&
            !renamedSupportedSource)
            return;
        ScheduleRefresh();
    }

    private void CatalogWatcherError(object sender, ErrorEventArgs e)
    {
        Log.LogWarning(e.GetException(), "Catalog watcher overflowed; scheduling a full refresh");
        ScheduleRefresh();
    }

    private void CatalogRootRegistryChanged(object? sender, string catalogPath)
    {
        if (string.Equals(catalogPath, _catalog.CatalogPath, StringComparison.OrdinalIgnoreCase))
            ScheduleRefresh();
    }

    private void ScheduleRefresh()
    {
        if (_disposed || _shutdown.IsCancellationRequested)
            return;

        var next = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        var previous = Interlocked.Exchange(ref _debounceCancellation, next);
        previous?.Cancel();
        previous?.Dispose();

        _ = BackgroundTaskTracker.Queue("catalog-delta-rescan", async () =>
        {
            try
            {
                // The debounce covers the wait only. A newer change mustn't cancel a scan that is
                // running, or someone saving into the folder could keep it from ever finishing.
                await Task.Delay(_debounce, next.Token).ConfigureAwait(false);
                // One refresh waits behind a running scan; changes after it ride along with it.
                if (Interlocked.Exchange(ref _refreshWaiting, 1) == 1)
                    return;
                await RefreshNowAsync(_shutdown.Token, () => Volatile.Write(ref _refreshWaiting, 0)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (next.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _rescanOwed = true;
                Log.LogWarning(ex, "A catalog refresh after a folder change failed; the next tick tries again");
            }
            finally
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref _debounceCancellation, null, next), next))
                    next.Dispose();
            }
        }, next.Token);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CatalogService.RootRegistryChanged -= CatalogRootRegistryChanged;
        _shutdown.Cancel();
        var debounce = Interlocked.Exchange(ref _debounceCancellation, null);
        debounce?.Cancel();
        debounce?.Dispose();
        lock (_watcherGate)
        {
            foreach (var watcher in _watchers)
                watcher.Dispose();
            _watchers.Clear();
        }
        _shutdown.Dispose();
    }
}
