using System.Globalization;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using ImageMagick;
using Images.Localization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public sealed record CatalogTextCandidate(string Path, long SizeBytes, long ModifiedUnix);

public sealed record CatalogTextMatch(string SourcePath, string Snippet);

public sealed record CatalogAssetRecord(
    string SourcePath,
    string Fingerprint,
    long SizeBytes,
    DateTimeOffset CreatedUtc,
    DateTimeOffset ModifiedUtc,
    int Width,
    int Height,
    string Format,
    string Codec,
    int? Rating,
    IReadOnlyList<string> Tags,
    string? SidecarPath,
    DateTimeOffset? SidecarModifiedUtc,
    DateTimeOffset ScannedUtc,
    string? Palette = null,
    CatalogExifFacts? Exif = null,
    ulong? PerceptualHash = null)
{
    public string FileName => Path.GetFileName(SourcePath);
    public string Folder => Path.GetDirectoryName(SourcePath) ?? "";

    /// <summary>"screenshot", "receipt", "document" or null (V40-41).</summary>
    public string? ContentKind { get; init; }
    public string DimensionsText => Width > 0 && Height > 0
        ? Strings.Format(nameof(Strings.CatalogDimensionsFormat), Width, Height)
        : Strings.CatalogDimensionsUnknown;

    /// <summary>Geo/time/camera EXIF facts, never null in practice (defaults to Empty).</summary>
    public CatalogExifFacts ExifFacts => Exif ?? CatalogExifFacts.Empty;

    /// <summary>
    /// V140-380: the sidecar was there but couldn't be read (held open, mid-write, over the size
    /// limit), so the stored rating, tags and sidecar facts are kept rather than cleared.
    /// </summary>
    public bool SidecarUnreadable { get; init; }
}

public sealed record CatalogRebuildResult(
    string? CatalogPath,
    IReadOnlyList<string> Roots,
    IReadOnlyList<CatalogAssetRecord> Assets,
    int FailedCount,
    DateTimeOffset ScannedUtc)
{
    public int IndexedCount => Assets.Count;
    public int ReusedCount { get; init; }
    public int UpdatedCount { get; init; }
    public int RemovedCount { get; init; }
    public IReadOnlyList<string> OfflineRoots { get; init; } = [];

    /// <summary>Online-only files the scan didn't read. One catalogued while it was on this PC keeps its row.</summary>
    public int LeftInCloudCount { get; init; }

    /// <summary>Folders the scan couldn't list. Everything catalogued under one keeps its row.</summary>
    public int UnreadableFolderCount { get; init; }
}

public sealed record CatalogRootRecord(
    string RootPath,
    DateTimeOffset? LastScannedUtc,
    int IndexedCount,
    int FailedCount,
    bool IsOnline);

public enum CatalogRelinkOutcome
{
    Relinked,
    NotARoot,
    FolderMissing,
    Overlaps,
    Mismatch,
    Failed,
}

/// <summary>What pointing a moved root at its new folder did. Only <see cref="CatalogRelinkOutcome.Relinked"/> changed anything.</summary>
public sealed record CatalogRelinkResult(
    CatalogRelinkOutcome Outcome,
    int MovedCount = 0,
    string? FromRoot = null,
    string? ToRoot = null,
    string? MismatchPath = null)
{
    public bool Succeeded => Outcome == CatalogRelinkOutcome.Relinked;
}

public sealed record CatalogAssetPage(
    IReadOnlyList<CatalogAssetRecord> Assets,
    int TotalMatched);

public sealed class CatalogService
{
    private const int CurrentSchemaVersion = 12;
    private const int SchemaCanaryId = 1;
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(CatalogService));
    private readonly string? _dbPath;
    private readonly string _connectionString;
    private bool _isAvailable;
    private IReadOnlyList<string> _rootsToRestore = [];
    private bool _announceSetAside;
    private const int InUseRetries = 3;
    private static readonly TimeSpan InUseRetryDelay = TimeSpan.FromMilliseconds(200);
    private readonly Func<string, CatalogSidecarFileSummary> _readSidecarFileSummary;
    private readonly Func<string, CancellationToken, string> _computeSha256;
    private readonly Func<string, OcrTextStats?> _readTextStats;

    public static event EventHandler<string>? RootRegistryChanged;

    /// <summary>Raised with the new name of a catalog that couldn't be read and was set aside.</summary>
    public static event EventHandler<string>? UnreadableCatalogSetAside;

    /// <summary>
    /// V140-242: raised with the catalog's path after <see cref="RefreshLocation"/> moved or
    /// cleared a photo's position, so an open photo map can redraw its pins. Any thread.
    /// </summary>
    public static event EventHandler<string>? LocationsChanged;

    public CatalogService()
        : this(CreateDefaultPath())
    {
    }

    public CatalogService(string? dbPath)
        : this(dbPath, ReadSidecarFileSummary, ComputeSha256)
    {
    }

    /// <param name="readTextStats">OCR for the receipt and document guess; tests pass their own.</param>
    internal CatalogService(string? dbPath, Func<string, OcrTextStats?> readTextStats)
        : this(dbPath, ReadSidecarFileSummary, ComputeSha256, readTextStats)
    {
    }

    internal CatalogService(
        string? dbPath,
        Func<string, CatalogSidecarFileSummary> readSidecarFileSummary,
        Func<string, CancellationToken, string> computeSha256,
        Func<string, OcrTextStats?>? readTextStats = null)
    {
        _readSidecarFileSummary = readSidecarFileSummary ?? throw new ArgumentNullException(nameof(readSidecarFileSummary));
        _computeSha256 = computeSha256 ?? throw new ArgumentNullException(nameof(computeSha256));
        _readTextStats = readTextStats ?? ContentKindClassifier.ReadTextStats;

        if (string.IsNullOrWhiteSpace(dbPath))
        {
            _dbPath = null;
            _connectionString = "";
            _isAvailable = false;
            return;
        }

        _dbPath = Path.GetFullPath(dbPath);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // Private cache under WAL: readers still observe committed writes through the WAL,
            // but each connection is isolated so a background Rebuild write transaction cannot
            // raise table-level SQLITE_LOCKED on a concurrent UI read (busy_timeout only retries
            // SQLITE_BUSY, not shared-cache SQLITE_LOCKED). Matches SemanticSearchService.
            Cache = SqliteCacheMode.Private,
            DefaultTimeout = 5
        }.ToString();
        Initialize();
    }

    /// <summary>True when another program holds catalog.db open, so the library is off until it opens.</summary>
    public bool IsInUse { get; private set; }

    /// <summary>Where a catalog that couldn't be read was moved, when that happened.</summary>
    public string? SetAsidePath { get; private set; }

    /// <summary>Tries again to open a catalog that was in use. True once it's open.</summary>
    public bool Reopen()
    {
        if (_isAvailable)
            return true;
        if (_dbPath is null)
            return false;

        Initialize();
        return _isAvailable;
    }

    private void Initialize()
    {
        _isAvailable = TryEnsureSchema(_dbPath!);
        if (!_isAvailable || !_announceSetAside)
            return;

        // The new catalog watches the same folders, and registering them starts the scan.
        _announceSetAside = false;
        foreach (var root in _rootsToRestore)
            RegisterRoot(root);
        _rootsToRestore = [];
        UnreadableCatalogSetAside?.Invoke(this, SetAsidePath!);
    }

    public string? CatalogPath => _dbPath;

    /// <summary>Where the default catalog lives, whether or not it exists yet.</summary>
    internal static string? DefaultCatalogPath => CreateDefaultPath();
    public bool IsAvailable => _isAvailable;
    internal string ConnectionStringForTests => _connectionString;

    /// <summary>
    /// New and changed files a scan has read are saved this many at a time, so a scan stopped
    /// partway keeps them and the next one doesn't read them again.
    /// </summary>
    internal int ScanSaveBatchSize { get; set; } = 200;

    /// <summary>Names the town nearest each photo's position so search finds it; tests pass their own table.</summary>
    internal ReverseGeocodeService PlaceNames { get; set; } = ReverseGeocodeService.Shared;

    public CatalogRebuildResult Rebuild(
        IEnumerable<string> roots,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var scannedUtc = DateTimeOffset.UtcNow;
        var normalizedRoots = NormalizeRoots(roots).ToList();
        if (!_isAvailable || normalizedRoots.Count == 0)
            return new CatalogRebuildResult(_dbPath, normalizedRoots, [], 0, scannedUtc);

        var existing = LoadExistingState();
        var dateRecheck = LoadDateRecheck();
        var redated = new List<(string Path, DateTimeOffset? CapturedUtc, int? OffsetMinutes)>();
        var currentPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var onlineRoots = normalizedRoots.Where(IsRootOnline).ToList();
        var offlineRoots = normalizedRoots.Except(onlineRoots, StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var path in existing.Keys)
        {
            if (offlineRoots.Any(root => IsPathWithinRoot(path, root)))
                currentPaths.Add(path);
        }

        var failed = 0;
        var reused = 0;
        var updated = 0;
        var leftInCloud = 0;
        var assets = new List<CatalogAssetRecord>();
        var resized = new List<(string Path, int Width, int Height)>();
        var rootStats = onlineRoots.ToDictionary(
            root => root,
            _ => new CatalogRootScanStats(),
            StringComparer.OrdinalIgnoreCase);

        var unreadable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Reused rows need at most one header, even when both their date and size are due.
        IEnumerable<(BrowseFile File, CatalogRootScanStats Stats, bool Resize)> Pending()
        {
            foreach (var candidate in CollectCandidateFiles(onlineRoots, unreadable, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = candidate.Path;
                var stats = rootStats[candidate.Root];
                currentPaths.Add(path);

                // Reading an online-only file would download it. It is catalogued once it is on this
                // PC, and a row made while it was keeps what it has.
                if (CloudFileState.IsOnlineOnly(path))
                {
                    leftInCloud++;
                    if (existing.ContainsKey(path))
                    {
                        reused++;
                        stats.IndexedCount++;
                    }
                    continue;
                }

                var change = existing.TryGetValue(path, out var cached)
                    ? GetChangeState(path, cached)
                    : CatalogFileChangeState.Changed;
                if (change is CatalogFileChangeState.Unchanged or CatalogFileChangeState.SidecarProbeDeferred)
                {
                    var resize = cached!.HasStoredSize;
                    if (resize || dateRecheck.Contains(path))
                        yield return (new BrowseFile(path), stats, resize);
                    reused++;
                    stats.IndexedCount++;
                    continue;
                }
                yield return (new BrowseFile(path, BrowseRead.Catalog), stats, false);
            }
        }

        foreach (var batch in Pending().Chunk(DecodeHostProtocol.MaxBatch))
        {
            var facts = ViewDecoder.ReadBatch(batch.Select(item => item.File).ToArray(), cancellationToken);
            for (var i = 0; i < batch.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (file, stats, resize) = batch[i];
                var path = file.Path;
                if (file.Read == BrowseRead.Header)
                {
                    // A file the decoder can't read still gets its date from its name, as before
                    // the reads moved out of process. One the decoder never reached waits.
                    var header = facts[i].Header;
                    if (resize && header is not null)
                        resized.Add((path, header.UprightSize.Width, header.UprightSize.Height));
                    if (dateRecheck.Contains(path) && !facts[i].IsNoReply)
                    {
                        var dated = header?.Exif is { CapturedUtc: not null } read
                            ? read
                            : CatalogExifFacts.Empty.WithCaptured(MetadataDate.FromFileName(path).Value);
                        redated.Add((path, dated.CapturedUtc, dated.CapturedOffsetMinutes));
                    }
                    continue;
                }

                try
                {
                    assets.Add(BuildAsset(path, facts[i], scannedUtc, cancellationToken));
                    updated++;
                    stats.IndexedCount++;
                    if (assets.Count >= ScanSaveBatchSize)
                        SaveScanBatch(assets, resized, redated, dateRecheck);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or MagickException or InvalidDataException or System.Xml.XmlException)
                {
                    failed++;
                    stats.FailedCount++;
                    Log.LogDebug(ex, "Could not catalog asset {Path}", path);
                }
            }
        }

        // A folder the walk couldn't list says nothing about the photos in it. Without this they
        // would be swept below as deleted, along with everything worked out for them.
        if (unreadable.Count > 0)
        {
            Log.LogWarning("The catalog scan could not list {Count} folders; their photos keep their rows", unreadable.Count);
            foreach (var path in existing.Keys)
            {
                if (unreadable.Any(folder => IsPathWithinRoot(path, folder)))
                    currentPaths.Add(path);
            }
        }

        using var conn = Open();
        using var tx = conn.BeginTransaction();

        var removed = RemoveStalePaths(conn, tx, existing.Keys, currentPaths);
        TouchScannedUtc(conn, tx, scannedUtc, currentPaths, existing.Keys);
        RemoveUnrequestedRoots(conn, tx, normalizedRoots);

        foreach (var asset in assets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UpsertAsset(conn, tx, asset);
        }
        foreach (var (path, width, height) in resized)
            UpdateSize(conn, tx, path, width, height);
        // A file read again in full has its date from the read; either way it's been looked at.
        foreach (var asset in assets)
            dateRecheck.Remove(asset.SourcePath);
        UpdateRecheckedDates(conn, tx, redated, dateRecheck.Count > 0);
        foreach (var root in onlineRoots)
        {
            var stats = rootStats[root];
            UpsertRoot(conn, tx, root, scannedUtc, stats.IndexedCount, stats.FailedCount);
        }
        foreach (var root in offlineRoots)
            EnsureRoot(conn, tx, root);
        tx.Commit();

        SortUnsortedContentKinds(conn, cancellationToken);
        FillColorGrids(conn, cancellationToken);
        FillPlaceNames(conn, cancellationToken);

        var allAssets = LoadAllAssets(conn);

        return new CatalogRebuildResult(_dbPath, normalizedRoots, allAssets, failed, scannedUtc)
        {
            ReusedCount = reused,
            UpdatedCount = updated,
            RemovedCount = removed,
            OfflineRoots = offlineRoots,
            LeftInCloudCount = leftInCloud,
            UnreadableFolderCount = unreadable.Count
        };
    }

    // Rows only go in here. Sweeping the rows of files that are gone waits for a complete walk,
    // since a walk stopped partway hasn't seen everything that is still there.
    private void SaveScanBatch(
        List<CatalogAssetRecord> assets,
        List<(string Path, int Width, int Height)> resized,
        List<(string Path, DateTimeOffset? CapturedUtc, int? OffsetMinutes)> redated,
        HashSet<string> dateRecheck)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        foreach (var asset in assets)
            UpsertAsset(conn, tx, asset);
        foreach (var (path, width, height) in resized)
            UpdateSize(conn, tx, path, width, height);
        foreach (var asset in assets)
            dateRecheck.Remove(asset.SourcePath);
        UpdateRecheckedDates(conn, tx, redated, anyLeft: false);
        tx.Commit();
        assets.Clear();
        resized.Clear();
        redated.Clear();
    }

    // Files catalogued before version 6, or added by a path that doesn't classify, get sorted
    // once from what the catalog already holds; only paper-colored pictures are opened for OCR.
    private void SortUnsortedContentKinds(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var pending = new List<(string Path, int Width, int Height, string Format, bool HasCamera, string? Palette)>();
        using (var read = conn.CreateCommand())
        {
            read.CommandText = "SELECT source_path, width, height, format, camera_make, palette FROM catalog_assets WHERE content_kind_state = 0;";
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                pending.Add((reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3),
                    !reader.IsDBNull(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
            }
        }

        foreach (var file in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (CloudFileState.IsOnlineOnly(file.Path))
                continue;
            var kind = ContentKindClassifier.Classify(file.Path, file.Width, file.Height, file.Format, file.HasCamera, file.Palette,
                File.Exists(file.Path) ? () => _readTextStats(file.Path) : null);
            using var write = conn.CreateCommand();
            write.CommandText = "UPDATE catalog_assets SET content_kind = $kind, content_kind_state = 1 WHERE source_path = $path AND content_kind_state = 0;";
            write.Parameters.AddWithValue("$kind", kind is null ? DBNull.Value : kind);
            write.Parameters.AddWithValue("$path", file.Path);
            write.ExecuteNonQuery();
        }
    }

    // New and changed files, and everything catalogued before version 7, get their sketch-search
    // color grid here, read from a small decode of the file.
    private static void FillColorGrids(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var pending = new List<string>();
        using (var read = conn.CreateCommand())
        {
            read.CommandText = "SELECT source_path FROM catalog_assets WHERE color_grid_state = 0 AND width > 0;";
            using var reader = read.ExecuteReader();
            while (reader.Read())
                pending.Add(reader.GetString(0));
        }

        foreach (var batch in pending.Where(path => !CloudFileState.IsOnlineOnly(path)).Chunk(DecodeHostProtocol.MaxBatch))
        {
            var facts = ViewDecoder.ReadBatch(batch.Select(path => new BrowseFile(path, BrowseRead.Grid)).ToArray(), cancellationToken);
            for (var i = 0; i < batch.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // A decoder that couldn't start read nothing, so the rest wait for the next scan
                // instead of being marked as files with no grid.
                if (facts[i].IsNoReply)
                    return;
                var path = batch[i];
                var grid = facts[i].Grid;
                using var write = conn.CreateCommand();
                write.CommandText = "UPDATE catalog_assets SET color_grid = $grid, color_grid_state = 1 WHERE source_path = $path AND color_grid_state = 0;";
                write.Parameters.AddWithValue("$grid", grid is null ? DBNull.Value : grid);
                write.Parameters.AddWithValue("$path", path);
                write.ExecuteNonQuery();
            }
        }
    }

    private const int PlaceBatchSize = 500;

    // V140-284: the town, region and country nearest each photo with a position, from the bundled
    // GeoNames table, so search finds photos by place. A row keeps the position it was looked up
    // for, so a photo whose position changed is looked up again and its old place never matches.
    // Saved in batches, so a scan stopped partway keeps what it looked up.
    private void FillPlaceNames(SqliteConnection conn, CancellationToken cancellationToken)
    {
        if (!PlaceNames.IsAvailable)
            return;

        try
        {
            using (var prune = conn.CreateCommand())
            {
                // The place of a photo that left the catalog or lost its position goes with it.
                prune.CommandText = """
                    DELETE FROM catalog_places WHERE source_path NOT IN (
                        SELECT source_path FROM catalog_assets WHERE gps_lat IS NOT NULL AND gps_lon IS NOT NULL);
                    """;
                prune.ExecuteNonQuery();
            }

            while (true)
            {
                var pending = new List<(string Path, double Latitude, double Longitude)>();
                using (var read = conn.CreateCommand())
                {
                    read.CommandText = """
                        SELECT a.source_path, a.gps_lat, a.gps_lon
                        FROM catalog_assets AS a
                        LEFT JOIN catalog_places AS p ON p.source_path = a.source_path
                        WHERE a.gps_lat IS NOT NULL AND a.gps_lon IS NOT NULL
                          AND (p.source_path IS NULL OR p.gps_lat <> a.gps_lat OR p.gps_lon <> a.gps_lon)
                        LIMIT $limit;
                        """;
                    read.Parameters.AddWithValue("$limit", PlaceBatchSize);
                    using var reader = read.ExecuteReader();
                    while (reader.Read())
                        pending.Add((reader.GetString(0), reader.GetDouble(1), reader.GetDouble(2)));
                }

                if (pending.Count == 0)
                    return;

                using (var tx = conn.BeginTransaction())
                {
                    foreach (var (path, latitude, longitude) in pending)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var place = PlaceNames.Lookup(latitude, longitude);
                        using var write = conn.CreateCommand();
                        write.Transaction = tx;
                        write.CommandText = """
                            INSERT INTO catalog_places (source_path, gps_lat, gps_lon, city, region, country)
                            VALUES ($path, $lat, $lon, $city, $region, $country)
                            ON CONFLICT(source_path) DO UPDATE SET
                                gps_lat = excluded.gps_lat,
                                gps_lon = excluded.gps_lon,
                                city = excluded.city,
                                region = excluded.region,
                                country = excluded.country;
                            """;
                        write.Parameters.AddWithValue("$path", path);
                        write.Parameters.AddWithValue("$lat", latitude);
                        write.Parameters.AddWithValue("$lon", longitude);
                        write.Parameters.AddWithValue("$city", NullIfBlank(place?.City));
                        write.Parameters.AddWithValue("$region", NullIfBlank(place?.Region));
                        write.Parameters.AddWithValue("$country", NullIfBlank(place?.Country));
                        write.ExecuteNonQuery();
                    }

                    tx.Commit();
                }

                if (pending.Count < PlaceBatchSize)
                    return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // A damaged place table leaves search without places; the scan itself has finished.
            Log.LogWarning(ex, "Could not read the place table {Path}", PlaceNames.IndexPath);
        }

        static object NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? DBNull.Value : value;
    }

    /// <summary>Every catalogued picture's 4x4 color grid, for sketch search.</summary>
    public IReadOnlyList<(string Path, byte[] Grid)> GetColorGrids()
    {
        var grids = new List<(string Path, byte[] Grid)>();
        if (!_isAvailable)
            return grids;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT source_path, color_grid FROM catalog_assets WHERE color_grid IS NOT NULL;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                grids.Add((reader.GetString(0), (byte[])reader.GetValue(1)));
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidCastException)
        {
            Log.LogDebug(ex, "Could not read catalog color grids");
        }

        return grids;
    }

    /// <summary>The screenshot, receipt or document guess for a catalogued file, or null.</summary>
    public string? GetContentKind(string path)
    {
        if (!_isAvailable || string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT content_kind FROM catalog_assets WHERE source_path = $path AND content_kind_state = 1 LIMIT 1;";
            cmd.Parameters.AddWithValue("$path", Path.GetFullPath(path));
            return cmd.ExecuteScalar() as string;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or ArgumentException)
        {
            Log.LogDebug(ex, "Could not read the content kind of {Path}", path);
            return null;
        }
    }

    /// <summary>Every sorted file's kind, cleared guesses included so they stay out of the albums.</summary>
    public IReadOnlyDictionary<string, CatalogContentKindState> GetContentKindStates()
    {
        var states = new Dictionary<string, CatalogContentKindState>(StringComparer.OrdinalIgnoreCase);
        if (!_isAvailable)
            return states;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT source_path, content_kind, content_kind_state FROM catalog_assets WHERE content_kind_state <> 0;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                states[reader.GetString(0)] = new CatalogContentKindState(reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt32(2) == 2);
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            Log.LogDebug(ex, "Could not read catalog content kinds");
        }

        return states;
    }

    /// <summary>Takes a file out of its screenshot, receipt or document album for good.</summary>
    public bool ClearContentKind(string path)
    {
        if (!_isAvailable || string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE catalog_assets SET content_kind = NULL, content_kind_state = 2 WHERE source_path = $path;";
            cmd.Parameters.AddWithValue("$path", Path.GetFullPath(path));
            return cmd.ExecuteNonQuery() > 0;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or ArgumentException)
        {
            Log.LogWarning(ex, "Could not clear the content kind of {Path}", path);
            return false;
        }
    }

    public IReadOnlyList<CatalogRootRecord> GetRoots()
    {
        var roots = new List<CatalogRootRecord>();
        if (!_isAvailable)
            return roots;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT root_path, last_scanned_utc, indexed_count, failed_count FROM catalog_roots ORDER BY root_path COLLATE NOCASE;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var path = reader.GetString(0);
                var scanned = reader.GetInt64(1);
                roots.Add(new CatalogRootRecord(
                    path,
                    scanned > 0 ? DateTimeOffset.FromUnixTimeSeconds(scanned) : null,
                    reader.GetInt32(2),
                    reader.GetInt32(3),
                    IsRootOnline(path)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            Log.LogWarning(ex, "Could not read catalog roots");
        }

        return roots;
    }

    public bool RegisterRoot(string root)
    {
        if (!_isAvailable || !TryNormalizeRoot(root, out var normalized) || !Directory.Exists(normalized))
            return false;

        try
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            EnsureRoot(conn, tx, normalized);
            tx.Commit();
            RootRegistryChanged?.Invoke(this, _dbPath ?? string.Empty);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            Log.LogWarning(ex, "Could not register catalog root {Root}", root);
            return false;
        }
    }

    public bool RemoveRoot(string root, bool deleteAssets = true)
    {
        if (!_isAvailable || !TryNormalizeRoot(root, out var normalized))
            return false;

        try
        {
            var retainedRoots = GetRoots()
                .Select(item => item.RootPath)
                .Where(path => !string.Equals(path, normalized, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var ownedPaths = deleteAssets
                ? LoadExistingState().Keys
                    .Where(path => IsPathWithinRoot(path, normalized))
                    .Where(path => !retainedRoots.Any(retainedRoot => IsPathWithinRoot(path, retainedRoot)))
                    .ToArray()
                : [];
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            foreach (var path in ownedPaths)
            {
                using var deleteAsset = conn.CreateCommand();
                deleteAsset.Transaction = tx;
                deleteAsset.CommandText = "DELETE FROM catalog_assets WHERE source_path = $path;";
                deleteAsset.Parameters.AddWithValue("$path", path);
                deleteAsset.ExecuteNonQuery();
            }

            using var deleteRoot = conn.CreateCommand();
            deleteRoot.Transaction = tx;
            deleteRoot.CommandText = "DELETE FROM catalog_roots WHERE root_path = $root;";
            deleteRoot.Parameters.AddWithValue("$root", normalized);
            var removed = deleteRoot.ExecuteNonQuery() > 0;
            tx.Commit();
            if (removed)
                RootRegistryChanged?.Invoke(this, _dbPath ?? string.Empty);
            return removed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            Log.LogWarning(ex, "Could not remove catalog root {Root}", root);
            return false;
        }
    }

    internal const int RelinkSampleSize = 8;

    /// <summary>
    /// Points a root whose folder moved at its new location. A sample of the root's files has to be at
    /// the same place under the new folder with the same size and contents; then every path under the
    /// root is rewritten in one transaction, so ratings, keywords and text read from the photos stay
    /// attached and nothing is read again. Faces live in the sidecars, which moved with the files.
    /// </summary>
    public CatalogRelinkResult RelinkRoot(string oldRoot, string newRoot, CancellationToken cancellationToken = default)
    {
        if (!_isAvailable)
            return new(CatalogRelinkOutcome.Failed);
        if (!TryNormalizeRoot(oldRoot, out var from))
            return new(CatalogRelinkOutcome.NotARoot);
        if (!TryNormalizeRoot(newRoot, out var to) || !Directory.Exists(to))
            return new(CatalogRelinkOutcome.FolderMissing);

        var roots = GetRoots().Select(root => root.RootPath).ToArray();
        var stored = roots.FirstOrDefault(root => string.Equals(root, from, StringComparison.OrdinalIgnoreCase));
        if (stored is null)
            return new(CatalogRelinkOutcome.NotARoot);
        from = stored;

        // A nested or overlapping root would leave some rows pointing at the old place, or take
        // rows another root still owns.
        if (IsPathWithinRoot(to, from) || IsPathWithinRoot(from, to) ||
            roots.Where(root => !string.Equals(root, from, StringComparison.OrdinalIgnoreCase))
                .Any(root => IsPathWithinRoot(to, root) || IsPathWithinRoot(root, to) ||
                             IsPathWithinRoot(from, root) || IsPathWithinRoot(root, from)))
            return new(CatalogRelinkOutcome.Overlaps, FromRoot: from, ToRoot: to);

        try
        {
            using var conn = Open();
            var assets = ReadRelinkAssets(conn, from);
            foreach (var asset in PickRelinkSample(assets))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var moved = MovePath(asset.SourcePath, from, to);
                if (!IsSameFileAt(moved, asset, cancellationToken))
                    return new(CatalogRelinkOutcome.Mismatch, FromRoot: from, ToRoot: to, MismatchPath: moved);
            }

            using var tx = conn.BeginTransaction();
            foreach (var asset in assets)
            {
                using var update = conn.CreateCommand();
                update.Transaction = tx;
                update.CommandText = "UPDATE catalog_assets SET source_path = $path, sidecar_path = $sidecar WHERE id = $id;";
                update.Parameters.AddWithValue("$path", MovePath(asset.SourcePath, from, to));
                update.Parameters.AddWithValue("$sidecar",
                    asset.SidecarPath is null ? DBNull.Value
                    : IsPathWithinRoot(asset.SidecarPath, from) ? MovePath(asset.SidecarPath, from, to)
                    : asset.SidecarPath);
                update.Parameters.AddWithValue("$id", asset.Id);
                update.ExecuteNonQuery();
            }

            RelinkPathColumn(conn, tx, "catalog_text_state", "source_path", from, to);
            RelinkPathColumn(conn, tx, "catalog_date_recheck", "source_path", from, to);
            RelinkPathColumn(conn, tx, "catalog_places", "source_path", from, to);
            RelinkPathColumn(conn, tx, "catalog_roots", "root_path", from, to);
            tx.Commit();
            RootRegistryChanged?.Invoke(this, _dbPath ?? string.Empty);
            return new(CatalogRelinkOutcome.Relinked, assets.Count, from, to);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            Log.LogWarning(ex, "Could not point catalog root {Root} at {NewRoot}", from, to);
            return new(CatalogRelinkOutcome.Failed, FromRoot: from, ToRoot: to);
        }
    }

    /// <summary>The path a file under <paramref name="from"/> has once that folder is at <paramref name="to"/>.</summary>
    internal static string MovePath(string path, string from, string to)
        => Path.Join(to, path[from.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

    /// <summary>Rewrites every value of a path column that sits under <paramref name="from"/>. Returns how many changed.</summary>
    internal static int RelinkPathColumn(SqliteConnection conn, SqliteTransaction tx, string table, string column, string from, string to)
    {
        var paths = new List<string>();
        using (var read = conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = $"SELECT {column} FROM {table};";
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                var path = reader.GetString(0);
                if (IsPathWithinRoot(path, from))
                    paths.Add(path);
            }
        }

        foreach (var path in paths)
        {
            using var update = conn.CreateCommand();
            update.Transaction = tx;
            update.CommandText = $"UPDATE {table} SET {column} = $new WHERE {column} = $old;";
            update.Parameters.AddWithValue("$new", MovePath(path, from, to));
            update.Parameters.AddWithValue("$old", path);
            update.ExecuteNonQuery();
        }

        return paths.Count;
    }

    private static List<RelinkAsset> ReadRelinkAssets(SqliteConnection conn, string root)
    {
        var assets = new List<RelinkAsset>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, source_path, fingerprint, size_bytes, sidecar_path FROM catalog_assets ORDER BY source_path COLLATE NOCASE;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var path = reader.GetString(1);
            if (IsPathWithinRoot(path, root))
                assets.Add(new RelinkAsset(reader.GetInt64(0), path, reader.GetString(2), reader.GetInt64(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        return assets;
    }

    // Spread across the folder, so a folder that only shares its first few files doesn't pass.
    private static IEnumerable<RelinkAsset> PickRelinkSample(IReadOnlyList<RelinkAsset> assets)
    {
        if (assets.Count <= RelinkSampleSize)
            return assets;
        return Enumerable.Range(0, RelinkSampleSize)
            .Select(i => assets[(int)((long)i * (assets.Count - 1) / (RelinkSampleSize - 1))]);
    }

    private bool IsSameFileAt(string path, RelinkAsset asset, CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != asset.SizeBytes)
                return false;
            // Reading an online-only file would download it; its size has to do.
            if (CloudFileState.IsOnlineOnly(path))
                return true;
            return string.Equals(_computeSha256(info.FullName, cancellationToken), asset.Fingerprint, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or NotSupportedException)
        {
            Log.LogDebug(ex, "Could not compare {Path} while pointing a root at its new folder", path);
            return false;
        }
    }

    private sealed record RelinkAsset(long Id, string SourcePath, string Fingerprint, long SizeBytes, string? SidecarPath);

    private CatalogFileChangeState GetChangeState(string path, CatalogFileSummary cached)
    {
        if (!cached.PerceptualHashAttempted)
            return CatalogFileChangeState.Changed;

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != cached.SizeBytes)
                return CatalogFileChangeState.Changed;
            var diskMtimeSeconds = ToOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds();
            var cachedMtimeSeconds = cached.ModifiedUtc.ToUnixTimeSeconds();
            if (diskMtimeSeconds != cachedMtimeSeconds)
                return CatalogFileChangeState.Changed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            Log.LogDebug(ex, "Could not inspect catalog source {Path}", path);
            return CatalogFileChangeState.Changed;
        }

        try
        {
            var sidecar = _readSidecarFileSummary(path);
            if (!string.Equals(sidecar.Path, cached.SidecarPath, StringComparison.OrdinalIgnoreCase))
                return CatalogFileChangeState.Changed;

            return ToUnixOrNull(sidecar.ModifiedUtc) == ToUnixOrNull(cached.SidecarModifiedUtc)
                ? CatalogFileChangeState.Unchanged
                : CatalogFileChangeState.Changed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Keep the cached row and retry the sidecar probe on the next rebuild. Re-hashing
            // the unchanged image cannot resolve a transient sidecar metadata failure.
            Log.LogDebug(ex, "Deferred transient catalog sidecar probe for {Path}", path);
            return CatalogFileChangeState.SidecarProbeDeferred;
        }
    }

    internal static CatalogSidecarFileSummary ReadSidecarFileSummary(string imagePath)
    {
        // The same lookup every sidecar write uses, so a JPEG beside a RAW file never takes the
        // RAW's photo.xmp for its own.
        var sidecarPath = SidecarCompanionFiles.SidecarPathFor(imagePath);
        try
        {
            _ = File.GetAttributes(sidecarPath);
            var info = new FileInfo(sidecarPath);
            return new CatalogSidecarFileSummary(sidecarPath, ToOffset(info.LastWriteTimeUtc));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new CatalogSidecarFileSummary(null, null);
        }
    }

    private static long? ToUnixOrNull(DateTimeOffset? value)
        => value?.ToUnixTimeSeconds();

    private static int RemoveStalePaths(
        SqliteConnection conn, SqliteTransaction tx,
        IEnumerable<string> existingPaths, HashSet<string> currentPaths)
    {
        var removed = 0;
        foreach (var path in existingPaths)
        {
            if (currentPaths.Contains(path)) continue;

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM catalog_assets WHERE source_path = $path;";
            cmd.Parameters.AddWithValue("$path", path);
            removed += cmd.ExecuteNonQuery();
        }
        return removed;
    }

    private static void TouchScannedUtc(
        SqliteConnection conn, SqliteTransaction tx,
        DateTimeOffset scannedUtc, HashSet<string> currentPaths, IEnumerable<string> existingPaths)
    {
        foreach (var path in existingPaths)
        {
            if (!currentPaths.Contains(path)) continue;

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE catalog_assets SET scanned_utc = $scanned WHERE source_path = $path;";
            cmd.Parameters.AddWithValue("$scanned", scannedUtc.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$path", path);
            cmd.ExecuteNonQuery();
        }
    }

    public CatalogAssetRecord? GetByPath(string sourcePath)
    {
        if (!_isAvailable || string.IsNullOrWhiteSpace(sourcePath))
            return null;

        try
        {
            var normalizedPath = Path.GetFullPath(sourcePath);
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, source_path, fingerprint, size_bytes, created_utc, modified_utc,
                       width, height, format, codec, rating, sidecar_path, sidecar_modified_utc, scanned_utc, palette,
                       gps_lat, gps_lon, captured_utc, camera_make, camera_model, lens_model, iso, focal_length, f_number, exposure_seconds, perceptual_hash
                FROM catalog_assets
                WHERE source_path = $path
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$path", normalizedPath);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return null;

            return ReadAsset(conn, reader);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            Log.LogWarning(ex, "Could not read catalog asset {Path}", sourcePath);
            return null;
        }
    }

    /// <summary>
    /// Re-reads one indexed photo's sidecar (rating, tags) after the app wrote to it, so the
    /// catalog shows the change without a rescan. Returns false when the photo isn't indexed or
    /// its sidecar can't be read right now; the stored marks then stay for the next scan.
    /// </summary>
    public bool RefreshSidecar(string sourcePath)
    {
        if (!_isAvailable || string.IsNullOrWhiteSpace(sourcePath))
            return false;

        try
        {
            var normalizedPath = Path.GetFullPath(sourcePath);
            var sidecar = ReadSidecarState(normalizedPath);
            if (sidecar.Unreadable)
                return false;
            var tags = WithPeople(sidecar.Tags, ReadEmbeddedPeople(normalizedPath));
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT id FROM catalog_assets WHERE source_path = $path LIMIT 1;";
            cmd.Parameters.AddWithValue("$path", normalizedPath);
            if (cmd.ExecuteScalar() is not { } idValue)
                return false;

            var assetId = Convert.ToInt64(idValue, CultureInfo.InvariantCulture);
            cmd.Parameters.Clear();
            cmd.CommandText = """
                UPDATE catalog_assets
                SET rating = $rating, sidecar_path = $sidecar, sidecar_modified_utc = $sidecarModified
                WHERE id = $assetId;
                """;
            cmd.Parameters.AddWithValue("$rating", sidecar.Rating is null ? DBNull.Value : sidecar.Rating.Value);
            cmd.Parameters.AddWithValue("$sidecar", sidecar.Path is null ? DBNull.Value : sidecar.Path);
            cmd.Parameters.AddWithValue("$sidecarModified", sidecar.ModifiedUtc is null ? DBNull.Value : sidecar.ModifiedUtc.Value.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$assetId", assetId);
            cmd.ExecuteNonQuery();

            cmd.Parameters.Clear();
            cmd.CommandText = "DELETE FROM catalog_tags WHERE asset_id = $assetId;";
            cmd.Parameters.AddWithValue("$assetId", assetId);
            cmd.ExecuteNonQuery();
            foreach (var tag in tags)
            {
                cmd.Parameters.Clear();
                cmd.CommandText = "INSERT OR IGNORE INTO catalog_tags (asset_id, tag) VALUES ($assetId, $tag);";
                cmd.Parameters.AddWithValue("$assetId", assetId);
                cmd.Parameters.AddWithValue("$tag", tag);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            Log.LogWarning(ex, "Could not refresh the catalog sidecar for {Path}", sourcePath);
            return false;
        }
    }

    /// <summary>
    /// Sets one indexed photo's map position after the app wrote a new location, or clears it.
    /// Returns false when the photo isn't indexed.
    /// </summary>
    /// <summary>
    /// Makes the next scan read a photo again although its size and modified date look the same,
    /// as after a save that keeps the original date (V140-227).
    /// </summary>
    public bool MarkChanged(string sourcePath)
    {
        if (!_isAvailable || string.IsNullOrWhiteSpace(sourcePath))
            return false;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE catalog_assets SET size_bytes = -1 WHERE source_path = $path;";
            cmd.Parameters.AddWithValue("$path", Path.GetFullPath(sourcePath));
            return cmd.ExecuteNonQuery() > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            Log.LogWarning(ex, "Could not mark catalog asset {Path} as changed", sourcePath);
            return false;
        }
    }

    /// <summary>Never creates a catalog; only tells one that's already there.</summary>
    public static void MarkChangedInExisting(string sourcePath)
    {
        var path = DefaultCatalogPath;
        if (path is not null && File.Exists(path))
            new CatalogService(path).MarkChanged(sourcePath);
    }

    public bool RefreshLocation(string sourcePath, double? latitude, double? longitude)
    {
        if (!_isAvailable || string.IsNullOrWhiteSpace(sourcePath))
            return false;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE catalog_assets SET gps_lat = $lat, gps_lon = $lon WHERE source_path = $path;";
            var known = latitude is not null && longitude is not null;
            cmd.Parameters.AddWithValue("$lat", known ? latitude!.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$lon", known ? longitude!.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$path", Path.GetFullPath(sourcePath));
            if (cmd.ExecuteNonQuery() == 0)
                return false;

            // The place looked up for the old position goes too; the next scan looks up the new one.
            using var place = conn.CreateCommand();
            place.CommandText = "DELETE FROM catalog_places WHERE source_path = $path;";
            place.Parameters.AddWithValue("$path", Path.GetFullPath(sourcePath));
            place.ExecuteNonQuery();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            Log.LogWarning(ex, "Could not refresh the catalog location for {Path}", sourcePath);
            return false;
        }

        LocationsChanged?.Invoke(this, _dbPath ?? string.Empty);
        return true;
    }

    /// <summary>
    /// Every indexed photo with a map position, by path, for the photo map. Reads only the path
    /// and the two numbers, so even a large catalog comes back in one pass.
    /// </summary>
    public IReadOnlyList<MapPin> GetLocatedPhotos(CancellationToken cancellationToken = default)
    {
        var pins = new List<MapPin>();
        if (!_isAvailable)
            return pins;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT source_path, gps_lat, gps_lon
                FROM catalog_assets
                WHERE gps_lat IS NOT NULL AND gps_lon IS NOT NULL
                ORDER BY source_path COLLATE NOCASE;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                pins.Add(new MapPin(reader.GetString(0), reader.GetDouble(1), reader.GetDouble(2)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            Log.LogWarning(ex, "Could not read the catalog's photo locations");
            return [];
        }

        return pins;
    }

    public IReadOnlyList<CatalogAssetRecord> GetAllAssets(int limit = 1000)
    {
        var assets = new List<CatalogAssetRecord>();
        if (!_isAvailable || limit <= 0)
            return assets;

        limit = Math.Min(limit, 50_000);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, source_path, fingerprint, size_bytes, created_utc, modified_utc,
                       width, height, format, codec, rating, sidecar_path, sidecar_modified_utc, scanned_utc, palette,
                       gps_lat, gps_lon, captured_utc, camera_make, camera_model, lens_model, iso, focal_length, f_number, exposure_seconds, perceptual_hash
                FROM catalog_assets
                ORDER BY source_path COLLATE NOCASE
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$limit", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                assets.Add(ReadAsset(conn, reader));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            Log.LogWarning(ex, "Could not read catalog assets");
        }

        return assets;
    }

    public IReadOnlyList<CatalogAssetRecord> GetGeoTimedAssets(int limit = 1000)
    {
        var assets = new List<CatalogAssetRecord>();
        if (!_isAvailable || limit <= 0)
            return assets;

        limit = Math.Min(limit, 50_000);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, source_path, fingerprint, size_bytes, created_utc, modified_utc,
                       width, height, format, codec, rating, sidecar_path, sidecar_modified_utc, scanned_utc, palette,
                       gps_lat, gps_lon, captured_utc, camera_make, camera_model, lens_model, iso, focal_length, f_number, exposure_seconds, perceptual_hash
                FROM catalog_assets
                WHERE gps_lat IS NOT NULL AND gps_lon IS NOT NULL AND captured_utc IS NOT NULL
                ORDER BY captured_utc DESC, source_path COLLATE NOCASE
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$limit", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                assets.Add(ReadAsset(conn, reader));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            Log.LogWarning(ex, "Could not read geo/time catalog assets");
        }

        return assets;
    }

    public IReadOnlyList<CatalogAssetRecord> GetTimelineAssets(int limit = 1000)
    {
        var assets = new List<CatalogAssetRecord>();
        if (!_isAvailable || limit <= 0)
            return assets;

        limit = Math.Min(limit, 50_000);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                WITH recent_captured AS (
                    SELECT *, captured_utc AS effective_utc
                    FROM catalog_assets
                    WHERE captured_utc IS NOT NULL
                    ORDER BY captured_utc DESC
                    LIMIT $limit
                ),
                recent_modified AS (
                    SELECT *, modified_utc AS effective_utc
                    FROM catalog_assets
                    WHERE captured_utc IS NULL
                    ORDER BY modified_utc DESC
                    LIMIT $limit
                ),
                recent AS (
                    SELECT * FROM recent_captured
                    UNION ALL
                    SELECT * FROM recent_modified
                )
                SELECT id, source_path, fingerprint, size_bytes, created_utc, modified_utc,
                       width, height, format, codec, rating, sidecar_path, sidecar_modified_utc, scanned_utc, palette,
                       gps_lat, gps_lon, captured_utc, camera_make, camera_model, lens_model, iso, focal_length, f_number, exposure_seconds, perceptual_hash
                FROM recent
                ORDER BY effective_utc DESC, source_path COLLATE NOCASE
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$limit", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                assets.Add(ReadAsset(conn, reader));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            Log.LogWarning(ex, "Could not read catalog timeline assets");
        }

        return assets;
    }

    public IReadOnlyList<string> GetIndexedFolders()
    {
        var folders = new List<string>();
        if (!_isAvailable)
            return folders;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT DISTINCT path_directory_name(source_path) AS folder
                FROM catalog_assets
                WHERE folder IS NOT NULL AND folder <> ''
                ORDER BY folder COLLATE NOCASE;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                folders.Add(reader.GetString(0));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            Log.LogWarning(ex, "Could not read indexed catalog folders");
        }

        return folders;
    }

    /// <summary>The people named in the library, as the <c>person:</c> tags a people search matches.</summary>
    public IReadOnlyList<string> GetPersonTags()
        => ReadStrings(
            "SELECT DISTINCT tag FROM catalog_tags WHERE tag LIKE 'person:%' ORDER BY tag;",
            tag: null,
            "Could not read the people named in the catalog");

    /// <summary>The photos carrying exactly this tag.</summary>
    public IReadOnlyList<string> GetPathsWithTag(string tag)
        => string.IsNullOrWhiteSpace(tag)
            ? []
            : ReadStrings(
                """
                SELECT a.source_path
                FROM catalog_assets AS a
                JOIN catalog_tags AS t ON t.asset_id = a.id
                WHERE t.tag = $tag COLLATE NOCASE
                ORDER BY a.source_path;
                """,
                tag.Trim(),
                "Could not read the photos with a catalog tag");

    private IReadOnlyList<string> ReadStrings(string sql, string? tag, string failure)
    {
        var values = new List<string>();
        if (!_isAvailable)
            return values;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            if (tag is not null)
                cmd.Parameters.AddWithValue("$tag", tag);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                values.Add(reader.GetString(0));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            Log.LogWarning(ex, "{Failure}", failure);
        }

        return values;
    }

    public CatalogAssetPage QueryByFolder(string folder, int limit = 500)
    {
        if (!_isAvailable || string.IsNullOrWhiteSpace(folder) || limit <= 0)
            return new CatalogAssetPage([], 0);

        try
        {
            var normalizedFolder = Path.GetFullPath(folder)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            limit = Math.Min(limit, 50_000);
            using var conn = Open();

            const string predicate = "path_directory_name(a.source_path) = $folder COLLATE NOCASE";
            var totalMatched = CountAssets(conn, predicate, cmd => cmd.Parameters.AddWithValue("$folder", normalizedFolder));
            var assets = ReadAssetPage(
                conn,
                predicate,
                "a.source_path COLLATE NOCASE",
                limit,
                cmd => cmd.Parameters.AddWithValue("$folder", normalizedFolder));
            return new CatalogAssetPage(assets, totalMatched);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            Log.LogWarning(ex, "Could not query catalog folder {Folder}", folder);
            return new CatalogAssetPage([], 0);
        }
    }

    public CatalogAssetPage Search(string query, int limit = 200)
    {
        if (!_isAvailable || string.IsNullOrWhiteSpace(query) || limit <= 0)
            return new CatalogAssetPage([], 0);

        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (terms.Length == 0)
            return new CatalogAssetPage([], 0);

        // V140-371: "-word" leaves out what matches the word; "-" alone and "--x" are searched as written.
        var excluded = terms.Select(term => term.Length > 1 && term[0] == '-' && term[1] != '-').ToArray();
        var words = terms.Select((term, i) => excluded[i] ? term[1..] : term).ToArray();
        var taken = words.Select(ParseTakenTerm).ToArray();

        limit = Math.Min(limit, 50_000);
        try
        {
            using var conn = Open();
            var predicate = BuildSearchPredicate(excluded, taken);
            Action<SqliteCommand> addParameters = cmd =>
            {
                for (var i = 0; i < words.Length; i++)
                {
                    if (taken[i] is { Undated: false, Start: var start, End: var end })
                    {
                        cmd.Parameters.AddWithValue($"$takenFrom{i}", ClockSeconds(start));
                        cmd.Parameters.AddWithValue($"$takenTo{i}", ClockSeconds(end));
                        cmd.Parameters.AddWithValue($"$takenFromUtc{i}", PcClockToUnixSeconds(start));
                        cmd.Parameters.AddWithValue($"$takenToUtc{i}", PcClockToUnixSeconds(end));
                    }
                    else if (taken[i] is null)
                    {
                        cmd.Parameters.AddWithValue($"$term{i}", $"%{EscapeLikePattern(words[i])}%");
                    }
                }
            };

            var totalMatched = CountAssets(conn, predicate, addParameters);
            var assets = ReadAssetPage(
                conn,
                predicate,
                "a.source_path COLLATE NOCASE",
                limit,
                addParameters);
            return new CatalogAssetPage(assets, totalMatched);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            Log.LogWarning(ex, "Could not search catalog assets");
            return new CatalogAssetPage([], 0);
        }
    }

    /// <summary>Catalogued photos whose text hasn't been read at their current size and modified time.</summary>
    internal IReadOnlyList<CatalogTextCandidate> GetTextIndexCandidates()
    {
        if (!_isAvailable)
            return [];

        try
        {
            using var conn = Open();
            using (var prune = conn.CreateCommand())
            {
                // Text of photos that left the catalog goes with them.
                prune.CommandText = """
                    DELETE FROM catalog_text WHERE rowid IN (
                        SELECT text_rowid FROM catalog_text_state
                        WHERE text_rowid IS NOT NULL AND source_path NOT IN (SELECT source_path FROM catalog_assets));
                    DELETE FROM catalog_text_state WHERE source_path NOT IN (SELECT source_path FROM catalog_assets);
                    """;
                prune.ExecuteNonQuery();
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT a.source_path, a.size_bytes, a.modified_utc
                FROM catalog_assets AS a
                LEFT JOIN catalog_text_state AS s ON s.source_path = a.source_path
                WHERE s.source_path IS NULL OR s.size_bytes <> a.size_bytes OR s.modified_utc <> a.modified_utc
                ORDER BY a.modified_utc DESC;
                """;
            using var reader = cmd.ExecuteReader();
            var pending = new List<CatalogTextCandidate>();
            while (reader.Read())
                pending.Add(new CatalogTextCandidate(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
            return pending;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or SqliteException)
        {
            Log.LogWarning(ex, "Could not list photos whose text needs reading");
            return [];
        }
    }

    /// <summary>Keeps the text read from one photo, replacing what was read before.</summary>
    internal bool StoreRecognizedText(CatalogTextCandidate file, string? text)
    {
        if (!_isAvailable)
            return false;

        try
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            using (var old = conn.CreateCommand())
            {
                old.Transaction = tx;
                old.CommandText = """
                    DELETE FROM catalog_text WHERE rowid = (
                        SELECT text_rowid FROM catalog_text_state WHERE source_path = $path);
                    """;
                old.Parameters.AddWithValue("$path", file.Path);
                old.ExecuteNonQuery();
            }

            object textRow = DBNull.Value;
            if (!string.IsNullOrWhiteSpace(text))
            {
                using var insert = conn.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText = "INSERT INTO catalog_text(body) VALUES ($body); SELECT last_insert_rowid();";
                insert.Parameters.AddWithValue("$body", SpaceCjk(text));
                textRow = Convert.ToInt64(insert.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            using (var state = conn.CreateCommand())
            {
                state.Transaction = tx;
                state.CommandText = """
                    INSERT INTO catalog_text_state(source_path, size_bytes, modified_utc, text_rowid)
                    VALUES ($path, $size, $modified, $row)
                    ON CONFLICT(source_path) DO UPDATE SET
                        size_bytes = excluded.size_bytes,
                        modified_utc = excluded.modified_utc,
                        text_rowid = excluded.text_rowid;
                    """;
                state.Parameters.AddWithValue("$path", file.Path);
                state.Parameters.AddWithValue("$size", file.SizeBytes);
                state.Parameters.AddWithValue("$modified", file.ModifiedUnix);
                state.Parameters.AddWithValue("$row", textRow);
                state.ExecuteNonQuery();
            }

            tx.Commit();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or SqliteException)
        {
            Log.LogWarning(ex, "Could not keep the text read from {Path}", file.Path);
            return false;
        }
    }

    /// <summary>Catalogued photos whose recognized text holds <paramref name="phrase"/>, best match first.</summary>
    public IReadOnlyList<CatalogTextMatch> SearchText(string phrase, int limit = 200)
    {
        var words = (phrase ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (!_isAvailable || words.Length == 0 || limit <= 0)
            return [];

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT s.source_path, snippet(catalog_text, 0, '', '', '...', 12)
                FROM catalog_text
                JOIN catalog_text_state AS s ON s.text_rowid = catalog_text.rowid
                JOIN catalog_assets AS a ON a.source_path = s.source_path
                WHERE catalog_text MATCH $phrase
                ORDER BY rank
                LIMIT $limit;
                """;
            // One quoted FTS5 string is a phrase query, and quoting keeps the user's words from
            // being read as query syntax.
            cmd.Parameters.AddWithValue("$phrase", "\"" + string.Join(' ', words.Select(SpaceCjk)).Replace("\"", "\"\"", StringComparison.Ordinal) + "\"");
            cmd.Parameters.AddWithValue("$limit", Math.Min(limit, 5_000));
            using var reader = cmd.ExecuteReader();
            var matches = new List<CatalogTextMatch>();
            while (reader.Read())
                matches.Add(new CatalogTextMatch(reader.GetString(0), reader.IsDBNull(1) ? "" : UnspaceCjk(reader.GetString(1))));
            return matches;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or SqliteException)
        {
            Log.LogWarning(ex, "Could not search the text in photos");
            return [];
        }
    }

    public CatalogAssetPage FindNear(
        double latitude,
        double longitude,
        double radiusKm,
        int limit = 200)
    {
        if (!_isAvailable || limit <= 0 ||
            !double.IsFinite(latitude) || latitude is < -90 or > 90 ||
            !double.IsFinite(longitude) || longitude is < -180 or > 180 ||
            !double.IsFinite(radiusKm) || radiusKm <= 0)
        {
            return new CatalogAssetPage([], 0);
        }

        limit = Math.Min(limit, 50_000);
        var angularDegrees = radiusKm / EarthRadiusKm * (180d / Math.PI);
        var minLatitude = Math.Max(-90d, latitude - angularDegrees);
        var maxLatitude = Math.Min(90d, latitude + angularDegrees);
        var longitudeScale = Math.Cos(latitude * Math.PI / 180d);
        var longitudeDelta = Math.Abs(longitudeScale) < 1e-12
            ? 180d
            : Math.Min(180d, angularDegrees / Math.Abs(longitudeScale));
        var minLongitude = NormalizeLongitude(longitude - longitudeDelta);
        var maxLongitude = NormalizeLongitude(longitude + longitudeDelta);

        var longitudePredicate = longitudeDelta >= 180d
            ? "1 = 1"
            : minLongitude <= maxLongitude
                ? "a.gps_lon BETWEEN $minLon AND $maxLon"
                : "(a.gps_lon >= $minLon OR a.gps_lon <= $maxLon)";
        var predicate = $"""
            a.gps_lat IS NOT NULL AND a.gps_lon IS NOT NULL
            AND a.gps_lat BETWEEN $minLat AND $maxLat
            AND {longitudePredicate}
            AND haversine_km(a.gps_lat, a.gps_lon, $latitude, $longitude) <= $radiusKm
            """;

        try
        {
            using var conn = Open();
            Action<SqliteCommand> addParameters = cmd =>
            {
                cmd.Parameters.AddWithValue("$minLat", minLatitude);
                cmd.Parameters.AddWithValue("$maxLat", maxLatitude);
                if (longitudeDelta < 180d)
                {
                    cmd.Parameters.AddWithValue("$minLon", minLongitude);
                    cmd.Parameters.AddWithValue("$maxLon", maxLongitude);
                }
                cmd.Parameters.AddWithValue("$latitude", latitude);
                cmd.Parameters.AddWithValue("$longitude", longitude);
                cmd.Parameters.AddWithValue("$radiusKm", radiusKm);
            };

            var totalMatched = CountAssets(conn, predicate, addParameters);
            var assets = ReadAssetPage(
                conn,
                predicate,
                "haversine_km(a.gps_lat, a.gps_lon, $latitude, $longitude), a.source_path COLLATE NOCASE",
                limit,
                addParameters);
            return new CatalogAssetPage(assets, totalMatched);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            // Never the point itself: logs go into support bundles.
            Log.LogWarning(ex, "Could not query catalog assets within {RadiusKm} km of a point", radiusKm);
            return new CatalogAssetPage([], 0);
        }
    }

    /// <summary>
    /// Returns catalogued assets whose GPS coordinates fall inside the bounding box, ordered by
    /// capture time (undated last). The primitive geo query behind trip detection, near-duplicate
    /// stacking, and geo-bounded smart collections. When <paramref name="minLongitude"/> is greater
    /// than <paramref name="maxLongitude"/> the box is treated as crossing the antimeridian.
    /// </summary>
    public IReadOnlyList<CatalogAssetRecord> FindWithinBounds(
        double minLatitude,
        double maxLatitude,
        double minLongitude,
        double maxLongitude,
        int limit = 1000)
    {
        var assets = new List<CatalogAssetRecord>();
        if (!_isAvailable || limit <= 0)
            return assets;

        limit = Math.Min(limit, 50_000);
        var lonClause = minLongitude <= maxLongitude
            ? "gps_lon BETWEEN $minLon AND $maxLon"
            : "(gps_lon >= $minLon OR gps_lon <= $maxLon)";
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT id, source_path, fingerprint, size_bytes, created_utc, modified_utc,
                       width, height, format, codec, rating, sidecar_path, sidecar_modified_utc, scanned_utc, palette,
                       gps_lat, gps_lon, captured_utc, camera_make, camera_model, lens_model, iso, focal_length, f_number, exposure_seconds, perceptual_hash
                FROM catalog_assets
                WHERE gps_lat IS NOT NULL AND gps_lon IS NOT NULL
                  AND gps_lat BETWEEN $minLat AND $maxLat
                  AND {lonClause}
                ORDER BY captured_utc IS NULL, captured_utc, source_path COLLATE NOCASE
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$minLat", minLatitude);
            cmd.Parameters.AddWithValue("$maxLat", maxLatitude);
            cmd.Parameters.AddWithValue("$minLon", minLongitude);
            cmd.Parameters.AddWithValue("$maxLon", maxLongitude);
            cmd.Parameters.AddWithValue("$limit", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                assets.Add(ReadAsset(conn, reader));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            Log.LogWarning(ex, "Could not query catalog assets by bounds");
        }

        return assets;
    }

    public void Clear()
    {
        if (!_isAvailable)
            return;

        using var conn = Open();
        using var tx = conn.BeginTransaction();
        ClearCatalog(conn, tx);
        tx.Commit();
    }

    private static string? CreateDefaultPath()
    {
        var directory = AppStorage.TryGetAppDirectory();
        return directory is null ? null : Path.Combine(directory, "catalog.db");
    }

    private bool TryEnsureSchema(string dbPath)
    {
        var inUseAttempts = 0;
        while (true)
        {
            // Checked before SQLite opens the file, because SQLite retries a sharing violation for
            // more than a second before it gives up.
            if (IsFileInUse(dbPath))
            {
                if (++inUseAttempts <= InUseRetries)
                {
                    Thread.Sleep(InUseRetryDelay);
                    continue;
                }

                return MarkInUse(null);
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
                EnsureSchema(dbPath);
                IsInUse = false;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or SqliteException)
            {
                // A damaged or unknown catalog is only derived data: keep it under a dated name and
                // start a new one, once. A catalog another program holds is left alone and retried.
                if (SetAsidePath is null && IsUnreadable(ex) && TrySetAside(dbPath, ex))
                    continue;

                if (IsBusy(ex))
                {
                    if (++inUseAttempts <= InUseRetries)
                    {
                        Thread.Sleep(InUseRetryDelay);
                        continue;
                    }

                    return MarkInUse(ex);
                }

                Log.LogWarning(ex, "catalog.db unavailable; catalog cache disabled for this session");
                return false;
            }
        }
    }

    private bool MarkInUse(Exception? ex)
    {
        IsInUse = true;
        Log.LogWarning(ex, "catalog.db is in use by another program; the library is off until it opens");
        return false;
    }

    private static bool IsUnreadable(Exception ex)
        => ex is UnreadableCatalogException || ex is SqliteException { SqliteErrorCode: SqliteCorrupt or SqliteNotADatabase };

    private static bool IsBusy(Exception ex)
        => ex is SqliteException { SqliteErrorCode: SqliteBusy or SqliteLocked };

    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;
    private const int SqliteCorrupt = 11;
    private const int SqliteNotADatabase = 26;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;

    private static bool IsFileInUse(string dbPath)
    {
        if (!File.Exists(dbPath))
            return false;

        try
        {
            using var probe = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is ErrorSharingViolation or ErrorLockViolation)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool TrySetAside(string dbPath, Exception reason)
    {
        var roots = TryReadRoots(dbPath);
        SqliteConnection.ClearAllPools();
        var aside = $"{dbPath}.set-aside-{DateTime.Now:yyyyMMdd-HHmmss}";
        if (File.Exists(aside))
            aside += "-" + Guid.NewGuid().ToString("N")[..8];

        try
        {
            File.Move(dbPath, aside);
            foreach (var sidecar in new[] { "-wal", "-shm" })
            {
                if (File.Exists(dbPath + sidecar))
                    File.Move(dbPath + sidecar, aside + sidecar);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.LogWarning(ex, "Could not set the unreadable catalog.db aside");
            return false;
        }

        Log.LogWarning(reason, "catalog.db couldn't be read; moved it to {Path} and started a new one", aside);
        SetAsidePath = aside;
        _rootsToRestore = roots;
        _announceSetAside = true;
        return true;
    }

    // Best effort: a damaged file often still has the list of watched folders on its first pages.
    private static IReadOnlyList<string> TryReadRoots(string dbPath)
    {
        try
        {
            var readOnly = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
            // A file already known to be damaged gets the same hardened connection as every store (V140-389).
            using var conn = SqliteConnectionPolicy.Open(readOnly);
            using var cmd = conn.CreateCommand();
            // NOT INDEXED reads the table's own pages. The primary key's index lives on a later page,
            // which a cut-off file loses first.
            cmd.CommandText = "SELECT root_path FROM catalog_roots NOT INDEXED;";
            using var reader = cmd.ExecuteReader();
            var roots = new List<string>();
            while (reader.Read())
                roots.Add(reader.GetString(0));
            return roots;
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException or IOException)
        {
            return [];
        }
    }

    private sealed class UnreadableCatalogException(string message) : InvalidOperationException(message);

    private void EnsureSchema(string dbPath)
    {
        var hadExistingDatabase = File.Exists(dbPath) && new FileInfo(dbPath).Length > 0;
        var current = ReadSchemaVersion();

        if (current > CurrentSchemaVersion)
            throw new UnreadableCatalogException(Strings.Format(nameof(Strings.CatalogSchemaTooNewFormat), current, CurrentSchemaVersion));

        string? newestBackup = null;
        for (var version = current; version < CurrentSchemaVersion; version++)
            newestBackup = ApplyGuardedMigration(dbPath, version, version + 1, hadExistingDatabase || version > 0) ?? newestBackup;

        using (var conn = Open())
        {
            EnsureSchemaCanary(conn, CurrentSchemaVersion);
            AssertSchemaCanary(conn, CurrentSchemaVersion);
            ValidateIntegrity(conn);
        }

        if (newestBackup is not null)
            PruneMigrationBackups(dbPath, newestBackup);
    }

    // Each upgrade step copies the whole catalog first, and every copy holds file paths and photo
    // places. Once an upgrade has gone through, the copy made last is the only one worth keeping.
    private static void PruneMigrationBackups(string dbPath, string keep)
    {
        var folder = Path.GetDirectoryName(dbPath);
        if (string.IsNullOrEmpty(folder))
            return;

        var prefix = Path.GetFileName(dbPath) + ".bak.v";
        foreach (var backup in Directory.EnumerateFiles(folder, prefix + "*"))
        {
            if (!Path.GetFileName(backup).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || string.Equals(backup, keep, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                File.Delete(backup);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.LogWarning(ex, "Could not delete an older catalog backup {Backup}", backup);
            }
        }
    }

    private int ReadSchemaVersion()
    {
        using var conn = Open();
        ConfigureCatalogPragmas(conn);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture);
    }

    /// <returns>The copy made before this step, or null when none was needed.</returns>
    private string? ApplyGuardedMigration(string dbPath, int fromVersion, int toVersion, bool createBackup)
    {
        string? backupPath = null;
        try
        {
            using (var preflight = Open())
            {
                ConfigureCatalogPragmas(preflight);
                ValidateIntegrity(preflight);
                CheckpointWal(preflight);
            }

            SqliteConnection.ClearAllPools();
            if (createBackup)
                backupPath = CreateMigrationBackup(dbPath, fromVersion, toVersion);

            using (var conn = Open())
            {
                ConfigureCatalogPragmas(conn);
                using var tx = conn.BeginTransaction();
                RunMigration(conn, tx, fromVersion, toVersion);
                SetSchemaVersion(conn, tx, toVersion);
                tx.Commit();

                EnsureSchemaCanary(conn, toVersion);
                AssertSchemaCanary(conn, toVersion);
                ValidateIntegrity(conn);
            }

            return backupPath;
        }
        catch
        {
            if (!string.IsNullOrWhiteSpace(backupPath))
                RestoreMigrationBackup(dbPath, backupPath);
            throw;
        }
    }

    private static void RunMigration(SqliteConnection conn, SqliteTransaction tx, int fromVersion, int toVersion)
    {
        if (fromVersion == 0 && toVersion == 1)
        {
            Migrate_0_to_1(conn, tx);
            return;
        }

        if (fromVersion == 1 && toVersion == 2)
        {
            Migrate_1_to_2(conn, tx);
            return;
        }

        if (fromVersion == 2 && toVersion == 3)
        {
            Migrate_2_to_3(conn, tx);
            return;
        }

        if (fromVersion == 3 && toVersion == 4)
        {
            Migrate_3_to_4(conn, tx);
            return;
        }

        if (fromVersion == 4 && toVersion == 5)
        {
            Migrate_4_to_5(conn, tx);
            return;
        }

        if (fromVersion == 5 && toVersion == 6)
        {
            Migrate_5_to_6(conn, tx);
            return;
        }

        if (fromVersion == 6 && toVersion == 7)
        {
            Migrate_6_to_7(conn, tx);
            return;
        }

        if (fromVersion == 7 && toVersion == 8)
        {
            Migrate_7_to_8(conn, tx);
            return;
        }

        if (fromVersion == 8 && toVersion == 9)
        {
            Migrate_8_to_9(conn, tx);
            return;
        }

        if (fromVersion == 9 && toVersion == 10)
        {
            Migrate_9_to_10(conn, tx);
            return;
        }

        if (fromVersion == 10 && toVersion == 11)
        {
            Migrate_10_to_11(conn, tx);
            return;
        }

        if (fromVersion == 11 && toVersion == 12)
        {
            Migrate_11_to_12(conn, tx);
            return;
        }

        throw new InvalidOperationException(Strings.Format(nameof(Strings.CatalogNoMigrationFormat), fromVersion, toVersion));
    }

    private static void Migrate_1_to_2(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "ALTER TABLE catalog_assets ADD COLUMN palette TEXT NULL;";
        cmd.ExecuteNonQuery();
    }

    private static void Migrate_2_to_3(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            ALTER TABLE catalog_assets ADD COLUMN gps_lat REAL NULL;
            ALTER TABLE catalog_assets ADD COLUMN gps_lon REAL NULL;
            ALTER TABLE catalog_assets ADD COLUMN captured_utc INTEGER NULL;
            ALTER TABLE catalog_assets ADD COLUMN camera_make TEXT NULL;
            ALTER TABLE catalog_assets ADD COLUMN camera_model TEXT NULL;
            ALTER TABLE catalog_assets ADD COLUMN lens_model TEXT NULL;
            ALTER TABLE catalog_assets ADD COLUMN iso INTEGER NULL;
            ALTER TABLE catalog_assets ADD COLUMN focal_length REAL NULL;
            ALTER TABLE catalog_assets ADD COLUMN f_number REAL NULL;
            ALTER TABLE catalog_assets ADD COLUMN exposure_seconds REAL NULL;
            CREATE INDEX IF NOT EXISTS ix_catalog_assets_captured ON catalog_assets(captured_utc);
            CREATE INDEX IF NOT EXISTS ix_catalog_assets_geo ON catalog_assets(gps_lat, gps_lon);
            """;
        cmd.ExecuteNonQuery();
    }

    private static void Migrate_3_to_4(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            ALTER TABLE catalog_assets ADD COLUMN perceptual_hash BLOB NULL;
            ALTER TABLE catalog_assets ADD COLUMN perceptual_hash_state INTEGER NOT NULL DEFAULT 0;
            """;
        cmd.ExecuteNonQuery();
    }

    // V40-41: content_kind_state is 0 until a file has been sorted, 1 after, and 2 once someone
    // has cleared a wrong guess, which keeps it cleared through later scans.
    private static void Migrate_5_to_6(SqliteConnection conn, SqliteTransaction tx)
    {
        // A catalog whose version number was set back by hand already has the columns.
        using var check = conn.CreateCommand();
        check.Transaction = tx;
        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('catalog_assets') WHERE name = 'content_kind';";
        var hasColumns = Convert.ToInt32(check.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = (hasColumns ? "" : """
            ALTER TABLE catalog_assets ADD COLUMN content_kind TEXT NULL;
            ALTER TABLE catalog_assets ADD COLUMN content_kind_state INTEGER NOT NULL DEFAULT 0;
            """) + "CREATE INDEX IF NOT EXISTS ix_catalog_assets_content_kind ON catalog_assets(content_kind);";
        cmd.ExecuteNonQuery();
    }

    // V40-23: a 4x4 grid of average colors per picture for sketch search. State 0 means not read
    // yet, so the next scan fills in every row catalogued before this version.
    private static void Migrate_6_to_7(SqliteConnection conn, SqliteTransaction tx)
    {
        using var check = conn.CreateCommand();
        check.Transaction = tx;
        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('catalog_assets') WHERE name = 'color_grid';";
        if (Convert.ToInt32(check.ExecuteScalar(), CultureInfo.InvariantCulture) > 0)
            return;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            ALTER TABLE catalog_assets ADD COLUMN color_grid BLOB NULL;
            ALTER TABLE catalog_assets ADD COLUMN color_grid_state INTEGER NOT NULL DEFAULT 0;
            """;
        cmd.ExecuteNonQuery();
    }

    // V140-31: the words Windows OCR read in each photo, searchable by phrase. The state table says
    // which size and modified time were read, so an unchanged photo isn't read again, and links to
    // the text by rowid because filtering an FTS5 table on any other column scans all of it.
    private static void Migrate_7_to_8(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE VIRTUAL TABLE IF NOT EXISTS catalog_text USING fts5(body, tokenize = 'unicode61 remove_diacritics 2');
            CREATE TABLE IF NOT EXISTS catalog_text_state (
                source_path   TEXT PRIMARY KEY COLLATE NOCASE,
                size_bytes    INTEGER NOT NULL,
                modified_utc  INTEGER NOT NULL,
                text_rowid    INTEGER NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    // Version 8 read only DateTimeOriginal, so a scan or export that carries just the digitized
    // date was catalogued with no date at all. The next scan reads those dates again, once,
    // without hashing the files a second time.
    private static void Migrate_8_to_9(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS catalog_date_recheck (
                source_path TEXT PRIMARY KEY COLLATE NOCASE
            );
            INSERT OR IGNORE INTO catalog_date_recheck (source_path)
            SELECT source_path FROM catalog_assets WHERE captured_utc IS NULL;
            """;
        cmd.ExecuteNonQuery();
    }

    // V140-284: the place each photo with a position was taken, for search. The next scan fills it
    // for every photo with a position, without reading the files again.
    private static void Migrate_9_to_10(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS catalog_places (
                source_path TEXT PRIMARY KEY COLLATE NOCASE,
                gps_lat     REAL NOT NULL,
                gps_lon     REAL NOT NULL,
                city        TEXT NULL,
                region      TEXT NULL,
                country     TEXT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    // V140-383: the offset each capture time was written in, so a day search reads the camera's clock.
    // Photos catalogued before version 12 get it when they are next read; until then the search
    // reads their time on this PC's clock.
    private static void Migrate_11_to_12(SqliteConnection conn, SqliteTransaction tx)
    {
        // A catalog whose version number was set back by hand already has the column.
        using var check = conn.CreateCommand();
        check.Transaction = tx;
        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('catalog_assets') WHERE name = 'captured_offset_min';";
        if (Convert.ToInt32(check.ExecuteScalar(), CultureInfo.InvariantCulture) > 0)
            return;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "ALTER TABLE catalog_assets ADD COLUMN captured_offset_min INTEGER NULL;";
        cmd.ExecuteNonQuery();
    }

    // V140-382: text read before version 11 kept each run of Chinese or Japanese characters as one
    // token, so a word inside one never matched. Those bodies are rewritten with every Han and kana
    // character spaced apart, as new text is stored.
    private static void Migrate_10_to_11(SqliteConnection conn, SqliteTransaction tx)
    {
        var rewritten = new List<(long RowId, string Body)>();
        using (var read = conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT rowid, body FROM catalog_text;";
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(1))
                    continue;
                var body = reader.GetString(1);
                var spaced = SpaceCjk(body);
                if (!ReferenceEquals(spaced, body))
                    rewritten.Add((reader.GetInt64(0), spaced));
            }
        }

        using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "UPDATE catalog_text SET body = $body WHERE rowid = $rowId;";
        var bodyParameter = update.Parameters.Add("$body", SqliteType.Text);
        var rowIdParameter = update.Parameters.Add("$rowId", SqliteType.Integer);
        foreach (var (rowId, body) in rewritten)
        {
            bodyParameter.Value = body;
            rowIdParameter.Value = rowId;
            update.ExecuteNonQuery();
        }
    }

    // V140-382: FTS5's unicode61 tokenizer keeps a run of Han or kana characters as one token. Each
    // such character becomes a token of its own, in the stored text and the query alike, so a
    // phrase query finds a word anywhere in a Chinese or Japanese line. Other text comes back as
    // the same string.
    internal static string SpaceCjk(string text)
    {
        var builder = new StringBuilder(text.Length + 16);
        var changed = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsCjk(rune))
            {
                if (builder.Length > 0 && builder[builder.Length - 1] != ' ')
                    builder.Append(' ');
                builder.Append(rune.ToString()).Append(' ');
                changed = true;
            }
            else if (rune.Value == ' ' && builder.Length > 0 && builder[builder.Length - 1] == ' ')
            {
                continue;
            }
            else
            {
                builder.Append(rune.ToString());
            }
        }

        return changed ? builder.ToString().TrimEnd(' ') : text;
    }

    // A match snippet without the spaces SpaceCjk put between characters.
    internal static string UnspaceCjk(string text)
    {
        var runes = text.EnumerateRunes().ToArray();
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < runes.Length; i++)
        {
            if (runes[i].Value == ' ' && i > 0 && i + 1 < runes.Length && IsCjk(runes[i - 1]) && IsCjk(runes[i + 1]))
                continue;
            builder.Append(runes[i].ToString());
        }

        return builder.ToString();
    }

    private static bool IsCjk(Rune rune) => rune.Value is
        (>= 0x3040 and <= 0x30FF) or    // Hiragana and Katakana
        (>= 0x31F0 and <= 0x31FF) or    // Katakana phonetic extensions
        (>= 0x3400 and <= 0x4DBF) or    // CJK extension A
        (>= 0x4E00 and <= 0x9FFF) or    // CJK unified ideographs
        (>= 0xF900 and <= 0xFAFF) or    // CJK compatibility ideographs
        (>= 0xFF66 and <= 0xFF9F) or    // Halfwidth katakana
        (>= 0x20000 and <= 0x3FFFF) or  // CJK extensions B onward
        0x3005 or 0x3006 or 0x3007;     // the iteration mark, closing mark and ideographic zero

    // Version 4 kept the size as stored, so a portrait phone photo was listed as landscape. The
    // next scan reads those sizes again, without hashing the files a second time.
    private static void Migrate_4_to_5(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE catalog_assets SET perceptual_hash_state = 2 WHERE perceptual_hash_state = 1;";
        cmd.ExecuteNonQuery();
    }

    private static void Migrate_0_to_1(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS catalog_assets (
                id                    INTEGER PRIMARY KEY AUTOINCREMENT,
                source_path           TEXT NOT NULL UNIQUE COLLATE NOCASE,
                fingerprint           TEXT NOT NULL,
                size_bytes            INTEGER NOT NULL,
                created_utc           INTEGER NOT NULL,
                modified_utc          INTEGER NOT NULL,
                width                 INTEGER NOT NULL,
                height                INTEGER NOT NULL,
                format                TEXT NOT NULL,
                codec                 TEXT NOT NULL,
                rating                INTEGER NULL,
                sidecar_path          TEXT NULL,
                sidecar_modified_utc  INTEGER NULL,
                scanned_utc           INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_catalog_assets_fingerprint ON catalog_assets(fingerprint);
            CREATE INDEX IF NOT EXISTS ix_catalog_assets_modified ON catalog_assets(modified_utc DESC);

            CREATE TABLE IF NOT EXISTS catalog_tags (
                asset_id INTEGER NOT NULL,
                tag      TEXT NOT NULL,
                PRIMARY KEY(asset_id, tag),
                FOREIGN KEY(asset_id) REFERENCES catalog_assets(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS ix_catalog_tags_tag ON catalog_tags(tag);

            CREATE TABLE IF NOT EXISTS catalog_roots (
                root_path       TEXT PRIMARY KEY NOT NULL COLLATE NOCASE,
                last_scanned_utc INTEGER NOT NULL,
                indexed_count    INTEGER NOT NULL,
                failed_count     INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS catalog_schema_canary (
                id             INTEGER PRIMARY KEY CHECK (id = 1),
                schema_version INTEGER NOT NULL,
                created_utc    INTEGER NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();

        EnsureSchemaCanary(conn, tx, 1);
    }

    private static void ConfigureCatalogPragmas(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA busy_timeout = 5000;
            PRAGMA journal_mode = WAL;
            PRAGMA foreign_keys = ON;
            """;
        cmd.ExecuteNonQuery();
    }

    private static void SetSchemaVersion(SqliteConnection conn, SqliteTransaction tx, int version)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA user_version = {version};";
        cmd.ExecuteNonQuery();
    }

    private static void EnsureSchemaCanary(SqliteConnection conn, int schemaVersion)
    {
        using var tx = conn.BeginTransaction();
        EnsureSchemaCanary(conn, tx, schemaVersion);
        tx.Commit();
    }

    private static void EnsureSchemaCanary(SqliteConnection conn, SqliteTransaction tx, int schemaVersion)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS catalog_schema_canary (
                id             INTEGER PRIMARY KEY CHECK (id = 1),
                schema_version INTEGER NOT NULL,
                created_utc    INTEGER NOT NULL
            );

            INSERT INTO catalog_schema_canary (id, schema_version, created_utc)
            VALUES (1, $schemaVersion, $createdUtc)
            ON CONFLICT(id) DO UPDATE SET schema_version = excluded.schema_version;
            """;
        cmd.Parameters.AddWithValue("$schemaVersion", schemaVersion);
        cmd.Parameters.AddWithValue("$createdUtc", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.ExecuteNonQuery();
    }

    private static void AssertSchemaCanary(SqliteConnection conn, int schemaVersion)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT schema_version
            FROM catalog_schema_canary
            WHERE id = $id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", SchemaCanaryId);
        var canaryVersion = Convert.ToInt32(cmd.ExecuteScalar() ?? -1, CultureInfo.InvariantCulture);
        if (canaryVersion != schemaVersion)
            throw new InvalidOperationException(Strings.Format(nameof(Strings.CatalogSchemaMismatchFormat), schemaVersion, canaryVersion));
    }

    private static void ValidateIntegrity(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA integrity_check;";
        var result = Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
            throw new UnreadableCatalogException(Strings.Format(nameof(Strings.CatalogIntegrityFailedFormat), result));
    }

    private static void CheckpointWal(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        cmd.ExecuteNonQuery();
    }

    private static string CreateMigrationBackup(string dbPath, int fromVersion, int toVersion)
    {
        var backupPath = UniqueBackupPath(dbPath, fromVersion, toVersion);
        File.Copy(dbPath, backupPath);
        return backupPath;
    }

    private static string UniqueBackupPath(string dbPath, int fromVersion, int toVersion)
    {
        var basePath = $"{dbPath}.bak.v{fromVersion}-{toVersion}";
        if (!File.Exists(basePath))
            return basePath;

        for (var i = 2; i < 10_000; i++)
        {
            var candidate = $"{basePath}.{i}";
            if (!File.Exists(candidate))
                return candidate;
        }

        return $"{basePath}.{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
    }

    private static void RestoreMigrationBackup(string dbPath, string backupPath)
    {
        try
        {
            SqliteConnection.ClearAllPools();
            TryDeleteSqliteSidecar(dbPath + "-wal");
            TryDeleteSqliteSidecar(dbPath + "-shm");
            File.Copy(backupPath, dbPath, overwrite: true);
            SqliteConnection.ClearAllPools();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            Log.LogError(ex, "Could not restore catalog migration backup {BackupPath}", backupPath);
        }
    }

    private static void TryDeleteSqliteSidecar(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            Log.LogDebug(ex, "Could not delete SQLite sidecar {Path}", path);
        }
    }

    private SqliteConnection Open()
    {
        var conn = SqliteConnectionPolicy.Open(_connectionString);
        conn.CreateFunction<string?, string?>(
            "path_directory_name",
            static path => string.IsNullOrWhiteSpace(path) ? null : Path.GetDirectoryName(path),
            isDeterministic: true);
        conn.CreateFunction<double, double, double, double, double>(
            "haversine_km",
            HaversineDistanceKm,
            isDeterministic: true);
        conn.CreateFunction<string?, string?>(
            "fold_text",
            FoldText,
            isDeterministic: true);
        ConfigureCatalogPragmas(conn);
        return conn;
    }

    private static int CountAssets(
        SqliteConnection conn,
        string predicate,
        Action<SqliteCommand> addParameters)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM catalog_assets AS a WHERE {predicate};";
        addParameters(cmd);
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture);
    }

    private static IReadOnlyList<CatalogAssetRecord> ReadAssetPage(
        SqliteConnection conn,
        string predicate,
        string orderBy,
        int limit,
        Action<SqliteCommand> addParameters)
    {
        var assets = new List<CatalogAssetRecord>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT a.id, a.source_path, a.fingerprint, a.size_bytes, a.created_utc, a.modified_utc,
                   a.width, a.height, a.format, a.codec, a.rating, a.sidecar_path, a.sidecar_modified_utc, a.scanned_utc, a.palette,
                   a.gps_lat, a.gps_lon, a.captured_utc, a.camera_make, a.camera_model, a.lens_model, a.iso, a.focal_length, a.f_number, a.exposure_seconds, a.perceptual_hash
            FROM catalog_assets AS a
            WHERE {predicate}
            ORDER BY {orderBy}
            LIMIT $limit;
            """;
        addParameters(cmd);
        cmd.Parameters.AddWithValue("$limit", limit);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            assets.Add(ReadAsset(conn, reader));
        return assets;
    }

    /// <summary>A <c>taken:</c> word (V140-383): a span of days on the camera's clock, or no date at all.</summary>
    private sealed record TakenTerm(DateTime Start, DateTime End, bool Undated);

    private static TakenTerm? ParseTakenTerm(string word)
    {
        const string key = "taken:";
        if (!word.StartsWith(key, StringComparison.OrdinalIgnoreCase) || word.Length == key.Length)
            return null;

        var value = word[key.Length..].Trim().ToLowerInvariant();
        if (value is "none" or "missing")
            return new TakenTerm(default, default, Undated: true);
        return AssetSmartFilterService.TryParseTaken(value, out var start, out var end)
            ? new TakenTerm(start, end, Undated: false)
            : null;
    }

    // A clock time as the seconds a UTC clock showing it would count, to compare with captured_utc
    // moved by the offset the camera wrote.
    private static long ClockSeconds(DateTime clock)
        => new DateTimeOffset(DateTime.SpecifyKind(clock, DateTimeKind.Unspecified), TimeSpan.Zero).ToUnixTimeSeconds();

    private static long PcClockToUnixSeconds(DateTime clock)
        => new DateTimeOffset(DateTime.SpecifyKind(clock, DateTimeKind.Local).ToUniversalTime()).ToUnixTimeSeconds();

    private static string BuildSearchPredicate(IReadOnlyList<bool> excluded, IReadOnlyList<TakenTerm?> taken)
    {
        var predicates = new string[excluded.Count];
        for (var i = 0; i < excluded.Count; i++)
        {
            var parameter = $"$term{i}";
            var match = taken[i] switch
            {
                { Undated: true } => "(a.captured_utc IS NULL)",
                // Photos catalogued before the offset was kept are read on this PC's clock.
                not null => $"""
                    (a.captured_utc IS NOT NULL AND CASE WHEN a.captured_offset_min IS NULL
                        THEN a.captured_utc >= $takenFromUtc{i} AND a.captured_utc < $takenToUtc{i}
                        ELSE a.captured_utc + a.captured_offset_min * 60 >= $takenFrom{i}
                         AND a.captured_utc + a.captured_offset_min * 60 < $takenTo{i} END)
                    """,
                null => $"""
                (a.source_path LIKE {parameter} ESCAPE '\' COLLATE NOCASE
                 OR a.format LIKE {parameter} ESCAPE '\' COLLATE NOCASE
                 OR a.codec LIKE {parameter} ESCAPE '\' COLLATE NOCASE
                 OR CAST(a.rating AS TEXT) LIKE {parameter} ESCAPE '\'
                 OR a.palette LIKE {parameter} ESCAPE '\' COLLATE NOCASE
                 OR a.camera_make LIKE {parameter} ESCAPE '\' COLLATE NOCASE
                 OR a.camera_model LIKE {parameter} ESCAPE '\' COLLATE NOCASE
                 OR a.lens_model LIKE {parameter} ESCAPE '\' COLLATE NOCASE
                 OR EXISTS (
                     SELECT 1 FROM catalog_tags AS t
                     WHERE t.asset_id = a.id
                       AND t.tag LIKE {parameter} ESCAPE '\' COLLATE NOCASE)
                 OR EXISTS (
                     SELECT 1 FROM catalog_places AS p
                     WHERE p.source_path = a.source_path
                       AND p.gps_lat = a.gps_lat AND p.gps_lon = a.gps_lon
                       AND (fold_text(p.city) LIKE fold_text({parameter}) ESCAPE '\'
                            OR fold_text(p.region) LIKE fold_text({parameter}) ESCAPE '\'
                            OR fold_text(p.country) LIKE fold_text({parameter}) ESCAPE '\')))
                """,
            };
            // An empty column makes its LIKE unknown, so a left-out word counts as matched only when
            // some field really holds it.
            predicates[i] = excluded[i] ? $"NOT COALESCE({match}, 0)" : match;
        }
        return string.Join(" AND ", predicates);
    }

    private static string EscapeLikePattern(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);

    /// <summary>
    /// V140-315: place names compare without accents or case in any script, so "zurich" and
    /// "ZÜRICH" find Zürich (SQLite's NOCASE folds only A to Z). The LIKE escapes \, % and _ have
    /// no accents or case, so an escaped search keeps them.
    /// </summary>
    private static string? FoldText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        string decomposed;
        try
        {
            decomposed = text.Normalize(NormalizationForm.FormD);
        }
        catch (ArgumentException)
        {
            // Text that isn't valid Unicode (a lone surrogate) can't be decomposed.
            decomposed = text;
        }

        var folded = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed.ToLowerInvariant())
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
                continue;

            if (SpellWithoutLetter(character) is { } spelling)
                folded.Append(spelling);
            else
                folded.Append(character);
        }

        return folded.ToString();
    }

    // V140-320: letters of their own, rather than a base letter with a mark, don't decompose, so
    // they are spelled the way they are typed without them: "tromso" finds Tromsø, "lodz" Łódź and
    // "strasse" a Straße. Upper-case forms are lowered first.
    private static string? SpellWithoutLetter(char letter) => letter switch
    {
        '\u00F8' => "o", // ø
        '\u00E6' => "ae", // æ
        '\u0153' => "oe", // œ
        '\u00DF' => "ss", // ß
        '\u0142' => "l", // ł
        '\u0111' or '\u00F0' => "d", // đ, ð
        '\u00FE' => "th", // þ
        '\u0131' => "i", // dotless ı
        _ => null,
    };

    private const double EarthRadiusKm = 6371.0088d;

    private static double HaversineDistanceKm(
        double latitude1,
        double longitude1,
        double latitude2,
        double longitude2)
    {
        var latitudeDelta = (latitude2 - latitude1) * Math.PI / 180d;
        var longitudeDelta = (longitude2 - longitude1) * Math.PI / 180d;
        var latitude1Radians = latitude1 * Math.PI / 180d;
        var latitude2Radians = latitude2 * Math.PI / 180d;
        var a = Math.Pow(Math.Sin(latitudeDelta / 2d), 2d) +
                Math.Cos(latitude1Radians) * Math.Cos(latitude2Radians) *
                Math.Pow(Math.Sin(longitudeDelta / 2d), 2d);
        return EarthRadiusKm * 2d * Math.Atan2(Math.Sqrt(a), Math.Sqrt(Math.Max(0d, 1d - a)));
    }

    private static double NormalizeLongitude(double longitude)
    {
        var normalized = (longitude + 180d) % 360d;
        if (normalized < 0d)
            normalized += 360d;
        return normalized - 180d;
    }

    /// <summary>Reads one file the way a scan would, without adding it to the catalog.</summary>
    internal CatalogAssetRecord ReadFileAsset(string path, CancellationToken cancellationToken = default)
        => BuildAsset(path, ViewDecoder.ReadBatch([new BrowseFile(path, BrowseRead.Catalog)], cancellationToken)[0],
            DateTimeOffset.UtcNow, cancellationToken);

    private CatalogAssetRecord BuildAsset(
        string path,
        BrowseFacts facts,
        DateTimeOffset scannedUtc,
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length <= 0)
            throw new IOException(Strings.CatalogMissingOrEmpty);

        // Documents are listed by name and sidecar without rendering them. A failed header
        // instead leaves this row for the next scan, as a damaged picture would.
        var header = facts.Header;
        if (header is null && facts.HeldType is null)
            throw new InvalidDataException(Strings.CatalogUnreadableHeader);

        var fingerprint = _computeSha256(info.FullName, cancellationToken);
        var (width, height) = header?.UprightSize ?? (0, 0);
        var sidecar = ReadSidecarState(info.FullName);
        var tags = WithPeople(sidecar.Tags, facts.People ?? []);
        var palette = facts.Palette;
        var exif = WithSidecarDate(WithSidecarLocation(header?.Exif ?? CatalogExifFacts.Empty, sidecar, info.FullName), sidecar);
        // A date from the file name would stand in for one the unread sidecar may hold; the upsert
        // keeps the stored date instead.
        if (!sidecar.Unreadable)
            exif = WithFileNameDate(exif, info.FullName);
        var format = Path.GetExtension(info.Name).TrimStart('.').ToUpperInvariant();
        var contentKind = header is null
            ? null
            : ContentKindClassifier.Classify(info.FullName, width, height, format, exif.CameraMake is not null, palette, () => _readTextStats(info.FullName));

        return new CatalogAssetRecord(
            info.FullName,
            fingerprint,
            info.Length,
            ToOffset(info.CreationTimeUtc),
            ToOffset(info.LastWriteTimeUtc),
            width,
            height,
            format,
            facts.HeldType ?? header!.Format.ToString(),
            sidecar.Rating,
            tags,
            sidecar.Path,
            sidecar.ModifiedUtc,
            scannedUtc,
            palette,
            exif,
            facts.PerceptualHash)
        {
            ContentKind = contentKind,
            SidecarUnreadable = sidecar.Unreadable
        };
    }

    /// <summary>
    /// A photo with no date of its own is filed under the one its sidecar holds, such as a Google
    /// Takeout import wrote (V140-191).
    /// </summary>
    private static CatalogExifFacts WithSidecarDate(CatalogExifFacts exif, SidecarState sidecar)
        => exif.CapturedUtc is null && sidecar.Taken is { } taken
            ? exif.WithCaptured(taken)
            : exif;

    /// <summary>A photo with no EXIF date is filed under a date its name holds (V140-235).</summary>
    private static CatalogExifFacts WithFileNameDate(CatalogExifFacts exif, string path)
        => exif.CapturedUtc is null && MetadataDate.FromFileName(path).Value is { } named
            ? exif.WithCaptured(named)
            : exif;

    /// <summary>
    /// A location Lightroom, digiKam or Images wrote to the sidecar is the photo's location, as it
    /// is for those programs; a JPEG's own location comes first, since Images writes there.
    /// </summary>
    private static CatalogExifFacts WithSidecarLocation(CatalogExifFacts exif, SidecarState sidecar, string path)
    {
        if (sidecar.Location is not { } place || (exif.HasGeo && MetadataWriteService.WritesEmbedded(path)))
            return exif;

        return exif with { Latitude = place.Latitude, Longitude = place.Longitude };
    }

    private HashSet<string> LoadDateRecheck()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!_isAvailable) return paths;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT source_path FROM catalog_date_recheck;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                paths.Add(reader.GetString(0));
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            Log.LogWarning(ex, "Could not load the photos whose capture date is owed a second look");
        }

        return paths;
    }

    // Fills a date where there was none and takes each looked-at photo off the list. Photos the
    // scan didn't reach (an offline folder) stay on it for the next scan.
    private static void UpdateRecheckedDates(
        SqliteConnection conn,
        SqliteTransaction tx,
        IReadOnlyList<(string Path, DateTimeOffset? CapturedUtc, int? OffsetMinutes)> redated,
        bool anyLeft)
    {
        using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = """
            UPDATE catalog_assets SET captured_utc = $captured, captured_offset_min = $capturedOffset
            WHERE source_path = $path AND captured_utc IS NULL;
            """;
        var captured = update.Parameters.Add("$captured", SqliteType.Integer);
        var capturedOffset = update.Parameters.Add("$capturedOffset", SqliteType.Integer);
        var path = update.Parameters.Add("$path", SqliteType.Text);

        using var done = conn.CreateCommand();
        done.Transaction = tx;
        done.CommandText = "DELETE FROM catalog_date_recheck WHERE source_path = $path;";
        var donePath = done.Parameters.Add("$path", SqliteType.Text);

        foreach (var (source, utc, offsetMinutes) in redated)
        {
            if (utc is not null)
            {
                captured.Value = utc.Value.ToUnixTimeSeconds();
                capturedOffset.Value = (object?)offsetMinutes ?? DBNull.Value;
                path.Value = source;
                update.ExecuteNonQuery();
            }

            donePath.Value = source;
            done.ExecuteNonQuery();
        }

        if (!anyLeft)
            return;

        // Rows read again in full this scan, and rows that are gone, need no second look.
        using var sweep = conn.CreateCommand();
        sweep.Transaction = tx;
        sweep.CommandText = """
            DELETE FROM catalog_date_recheck
            WHERE source_path NOT IN (SELECT source_path FROM catalog_assets)
               OR source_path IN (SELECT source_path FROM catalog_assets WHERE captured_utc IS NOT NULL);
            """;
        sweep.ExecuteNonQuery();
    }

    private static IEnumerable<string> NormalizeRoots(IEnumerable<string> roots)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            if (TryNormalizeRoot(root, out var fullPath) && seen.Add(fullPath))
                yield return fullPath;
        }
    }

    private static bool TryNormalizeRoot(string? root, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(root))
            return false;

        try
        {
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            return fullPath.Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsRootOnline(string root) => Directory.Exists(root) || File.Exists(root);

    internal static bool IsPathWithinRoot(string path, string root)
    {
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            return true;
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) || root.EndsWith(Path.AltDirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<CatalogCandidateFile> CollectCandidateFiles(
        IEnumerable<string> roots,
        HashSet<string> unreadable,
        CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(root))
            {
                if (SupportedImageFormats.IsSupported(root) && seen.Add(root))
                    yield return new CatalogCandidateFile(root, root);
                continue;
            }

            // The root answered when the scan began and doesn't now, so it dropped out mid-scan.
            if (!Directory.Exists(root))
            {
                unreadable.Add(root);
                continue;
            }

            foreach (var file in FolderWalker.EnumerateFiles(root, (folder, _) => unreadable.Add(folder)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (SupportedImageFormats.IsSupported(file) && seen.Add(file))
                    yield return new CatalogCandidateFile(root, file);
            }
        }
    }

    private static void ClearCatalog(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM catalog_tags;
            DELETE FROM catalog_assets;
            DELETE FROM catalog_roots;
            DELETE FROM catalog_text;
            DELETE FROM catalog_text_state;
            DELETE FROM catalog_places;
            """;
        cmd.ExecuteNonQuery();
    }

    private static void UpdateSize(SqliteConnection conn, SqliteTransaction tx, string path, int width, int height)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE catalog_assets SET width = $width, height = $height, perceptual_hash_state = 1 WHERE source_path = $path;";
        cmd.Parameters.AddWithValue("$width", width);
        cmd.Parameters.AddWithValue("$height", height);
        cmd.Parameters.AddWithValue("$path", path);
        cmd.ExecuteNonQuery();
    }

    private static void UpsertAsset(SqliteConnection conn, SqliteTransaction tx, CatalogAssetRecord asset)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO catalog_assets (
                source_path, fingerprint, size_bytes, created_utc, modified_utc,
                width, height, format, codec, rating, sidecar_path, sidecar_modified_utc, scanned_utc, palette,
                gps_lat, gps_lon, captured_utc, camera_make, camera_model, lens_model, iso, focal_length, f_number, exposure_seconds, perceptual_hash, perceptual_hash_state,
                content_kind, content_kind_state, captured_offset_min
            )
            VALUES (
                $path, $fingerprint, $size, $created, $modified,
                $width, $height, $format, $codec, $rating, $sidecar, $sidecarModified, $scanned, $palette,
                $gpsLat, $gpsLon, $captured, $cameraMake, $cameraModel, $lensModel, $iso, $focalLength, $fNumber, $exposureSeconds, $perceptualHash, 1,
                $contentKind, 1, $capturedOffset
            )
            ON CONFLICT(source_path) DO UPDATE SET
                fingerprint = excluded.fingerprint,
                size_bytes = excluded.size_bytes,
                created_utc = excluded.created_utc,
                modified_utc = excluded.modified_utc,
                width = excluded.width,
                height = excluded.height,
                format = excluded.format,
                codec = excluded.codec,
                rating = CASE WHEN $keepSidecar THEN catalog_assets.rating ELSE excluded.rating END,
                sidecar_path = CASE WHEN $keepSidecar THEN catalog_assets.sidecar_path ELSE excluded.sidecar_path END,
                sidecar_modified_utc = CASE WHEN $keepSidecar THEN catalog_assets.sidecar_modified_utc ELSE excluded.sidecar_modified_utc END,
                scanned_utc = excluded.scanned_utc,
                palette = excluded.palette,
                gps_lat = CASE WHEN $keepSidecar AND excluded.gps_lat IS NULL THEN catalog_assets.gps_lat ELSE excluded.gps_lat END,
                gps_lon = CASE WHEN $keepSidecar AND excluded.gps_lat IS NULL THEN catalog_assets.gps_lon ELSE excluded.gps_lon END,
                captured_utc = CASE WHEN $keepSidecar AND excluded.captured_utc IS NULL THEN catalog_assets.captured_utc ELSE excluded.captured_utc END,
                captured_offset_min = CASE WHEN $keepSidecar AND excluded.captured_utc IS NULL THEN catalog_assets.captured_offset_min ELSE excluded.captured_offset_min END,
                camera_make = excluded.camera_make,
                camera_model = excluded.camera_model,
                lens_model = excluded.lens_model,
                iso = excluded.iso,
                focal_length = excluded.focal_length,
                f_number = excluded.f_number,
                exposure_seconds = excluded.exposure_seconds,
                perceptual_hash = excluded.perceptual_hash,
                perceptual_hash_state = excluded.perceptual_hash_state,
                content_kind = CASE WHEN catalog_assets.content_kind_state = 2 THEN NULL ELSE excluded.content_kind END,
                content_kind_state = CASE WHEN catalog_assets.content_kind_state = 2 THEN 2 ELSE 1 END,
                color_grid = NULL,
                color_grid_state = 0;
            """;
        AddAssetParameters(cmd, asset);
        cmd.Parameters.AddWithValue("$keepSidecar", asset.SidecarUnreadable ? 1 : 0);
        cmd.ExecuteNonQuery();

        cmd.Parameters.Clear();
        cmd.CommandText = "SELECT id FROM catalog_assets WHERE source_path = $path LIMIT 1;";
        cmd.Parameters.AddWithValue("$path", asset.SourcePath);
        var assetId = Convert.ToInt64(cmd.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture);

        // An unread sidecar says nothing about the tags, so the stored ones stay and only the
        // file's own (its named faces) are added.
        if (!asset.SidecarUnreadable)
        {
            cmd.Parameters.Clear();
            cmd.CommandText = "DELETE FROM catalog_tags WHERE asset_id = $assetId;";
            cmd.Parameters.AddWithValue("$assetId", assetId);
            cmd.ExecuteNonQuery();
        }

        foreach (var tag in asset.Tags)
        {
            cmd.Parameters.Clear();
            cmd.CommandText = """
                INSERT OR IGNORE INTO catalog_tags (asset_id, tag)
                VALUES ($assetId, $tag);
                """;
            cmd.Parameters.AddWithValue("$assetId", assetId);
            cmd.Parameters.AddWithValue("$tag", tag);
            cmd.ExecuteNonQuery();
        }
    }

    private static void UpsertRoot(
        SqliteConnection conn,
        SqliteTransaction tx,
        string root,
        DateTimeOffset scannedUtc,
        int indexedCount,
        int failedCount)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO catalog_roots (root_path, last_scanned_utc, indexed_count, failed_count)
            VALUES ($root, $scanned, $indexed, $failed)
            ON CONFLICT(root_path) DO UPDATE SET
                last_scanned_utc = excluded.last_scanned_utc,
                indexed_count = excluded.indexed_count,
                failed_count = excluded.failed_count;
            """;
        cmd.Parameters.AddWithValue("$root", root);
        cmd.Parameters.AddWithValue("$scanned", scannedUtc.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$indexed", indexedCount);
        cmd.Parameters.AddWithValue("$failed", failedCount);
        cmd.ExecuteNonQuery();
    }

    private static void EnsureRoot(SqliteConnection conn, SqliteTransaction tx, string root)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO catalog_roots (root_path, last_scanned_utc, indexed_count, failed_count) VALUES ($root, 0, 0, 0);";
        cmd.Parameters.AddWithValue("$root", root);
        cmd.ExecuteNonQuery();
    }

    private static void RemoveUnrequestedRoots(SqliteConnection conn, SqliteTransaction tx, IReadOnlyCollection<string> requestedRoots)
    {
        using var read = conn.CreateCommand();
        read.Transaction = tx;
        read.CommandText = "SELECT root_path FROM catalog_roots;";
        var stored = new List<string>();
        using (var reader = read.ExecuteReader())
        {
            while (reader.Read())
                stored.Add(reader.GetString(0));
        }

        foreach (var root in stored.Where(root => !requestedRoots.Contains(root, StringComparer.OrdinalIgnoreCase)))
        {
            using var delete = conn.CreateCommand();
            delete.Transaction = tx;
            delete.CommandText = "DELETE FROM catalog_roots WHERE root_path = $root;";
            delete.Parameters.AddWithValue("$root", root);
            delete.ExecuteNonQuery();
        }
    }

    private static void AddAssetParameters(SqliteCommand cmd, CatalogAssetRecord asset)
    {
        cmd.Parameters.AddWithValue("$path", asset.SourcePath);
        cmd.Parameters.AddWithValue("$fingerprint", asset.Fingerprint);
        cmd.Parameters.AddWithValue("$size", asset.SizeBytes);
        cmd.Parameters.AddWithValue("$created", asset.CreatedUtc.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$modified", asset.ModifiedUtc.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$width", asset.Width);
        cmd.Parameters.AddWithValue("$height", asset.Height);
        cmd.Parameters.AddWithValue("$format", asset.Format);
        cmd.Parameters.AddWithValue("$codec", asset.Codec);
        cmd.Parameters.AddWithValue("$rating", asset.Rating is null ? DBNull.Value : asset.Rating.Value);
        cmd.Parameters.AddWithValue("$sidecar", asset.SidecarPath is null ? DBNull.Value : asset.SidecarPath);
        cmd.Parameters.AddWithValue("$sidecarModified", asset.SidecarModifiedUtc is null ? DBNull.Value : asset.SidecarModifiedUtc.Value.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$scanned", asset.ScannedUtc.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$palette", asset.Palette is null ? DBNull.Value : asset.Palette);
        cmd.Parameters.AddWithValue("$contentKind", asset.ContentKind is null ? DBNull.Value : asset.ContentKind);

        var exif = asset.ExifFacts;
        cmd.Parameters.AddWithValue("$gpsLat", exif.Latitude is null ? DBNull.Value : exif.Latitude.Value);
        cmd.Parameters.AddWithValue("$gpsLon", exif.Longitude is null ? DBNull.Value : exif.Longitude.Value);
        cmd.Parameters.AddWithValue("$captured", exif.CapturedUtc is null ? DBNull.Value : exif.CapturedUtc.Value.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$capturedOffset", exif.CapturedUtc is null ? DBNull.Value : (object?)exif.CapturedOffsetMinutes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cameraMake", exif.CameraMake is null ? DBNull.Value : exif.CameraMake);
        cmd.Parameters.AddWithValue("$cameraModel", exif.CameraModel is null ? DBNull.Value : exif.CameraModel);
        cmd.Parameters.AddWithValue("$lensModel", exif.LensModel is null ? DBNull.Value : exif.LensModel);
        cmd.Parameters.AddWithValue("$iso", exif.Iso is null ? DBNull.Value : exif.Iso.Value);
        cmd.Parameters.AddWithValue("$focalLength", exif.FocalLengthMm is null ? DBNull.Value : exif.FocalLengthMm.Value);
        cmd.Parameters.AddWithValue("$fNumber", exif.FNumber is null ? DBNull.Value : exif.FNumber.Value);
        cmd.Parameters.AddWithValue("$exposureSeconds", exif.ExposureSeconds is null ? DBNull.Value : exif.ExposureSeconds.Value);
        cmd.Parameters.AddWithValue("$perceptualHash", asset.PerceptualHash is null
            ? DBNull.Value
            : PerceptualHashService.ToBytes(asset.PerceptualHash.Value));
    }

    private static CatalogAssetRecord ReadAsset(SqliteConnection conn, SqliteDataReader reader)
    {
        var assetId = reader.GetInt64(0);
        return new CatalogAssetRecord(
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt64(3),
            FromUnix(reader.GetInt64(4)),
            FromUnix(reader.GetInt64(5)),
            reader.GetInt32(6),
            reader.GetInt32(7),
            reader.GetString(8),
            reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetInt32(10),
            ReadTags(conn, assetId),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.IsDBNull(12) ? null : FromUnix(reader.GetInt64(12)),
            FromUnix(reader.GetInt64(13)),
            reader.FieldCount > 14 && !reader.IsDBNull(14) ? reader.GetString(14) : null,
            ReadExifFacts(reader),
            ReadPerceptualHash(reader));
    }

    private static CatalogExifFacts ReadExifFacts(SqliteDataReader reader)
    {
        // Defensive against readers selecting the pre-v3 column set (palette was the last column).
        if (reader.FieldCount <= 24)
            return CatalogExifFacts.Empty;

        return new CatalogExifFacts(
            reader.IsDBNull(15) ? null : reader.GetDouble(15),
            reader.IsDBNull(16) ? null : reader.GetDouble(16),
            reader.IsDBNull(17) ? null : FromUnix(reader.GetInt64(17)),
            reader.IsDBNull(18) ? null : reader.GetString(18),
            reader.IsDBNull(19) ? null : reader.GetString(19),
            reader.IsDBNull(20) ? null : reader.GetString(20),
            reader.IsDBNull(21) ? null : reader.GetInt32(21),
            reader.IsDBNull(22) ? null : reader.GetDouble(22),
            reader.IsDBNull(23) ? null : reader.GetDouble(23),
            reader.IsDBNull(24) ? null : reader.GetDouble(24));
    }

    private static ulong? ReadPerceptualHash(SqliteDataReader reader)
    {
        if (reader.FieldCount <= 25 || reader.IsDBNull(25))
            return null;
        var bytes = (byte[])reader.GetValue(25);
        return bytes.Length == sizeof(ulong) ? PerceptualHashService.FromBytes(bytes) : null;
    }

    private static IReadOnlyList<string> ReadTags(SqliteConnection conn, long assetId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT tag FROM catalog_tags WHERE asset_id = $assetId ORDER BY tag;";
        cmd.Parameters.AddWithValue("$assetId", assetId);
        using var reader = cmd.ExecuteReader();
        var tags = new List<string>();
        while (reader.Read())
            tags.Add(reader.GetString(0));
        return tags;
    }

    private static string ComputeSha256(string path, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sha = SHA256.Create();
        var buffer = new byte[1024 * 128];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sha.TransformBlock(buffer, 0, read, null, 0);
        }
        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(sha.Hash ?? []).ToLowerInvariant();
    }

    private static SidecarState ReadSidecarState(string imagePath)
    {
        var sidecarPath = SidecarCompanionFiles.SidecarPathFor(imagePath);
        if (!File.Exists(sidecarPath))
            return new SidecarState(null, null, null, []);

        try
        {
            var info = new FileInfo(sidecarPath);
            var document = BoundedXmlReader.Load(sidecarPath, LoadOptions.None);
            var fields = XmpFieldEditor.Read(document);
            return new SidecarState(
                sidecarPath,
                ToOffset(info.LastWriteTimeUtc),
                ReadRating(document),
                ReadTags(document))
            {
                Location = fields.TryGetValue(MetadataField.Location, out var text) && GpsText.TryParse(text, out var place)
                    ? (place.Latitude, place.Longitude)
                    : null,
                Taken = fields.TryGetValue(MetadataField.CaptureDate, out var dateText) && CaptureDateText.TryParse(dateText, out var date)
                    ? date.Offset is { } offset
                        ? new DateTimeOffset(date.Local, offset)
                        : new DateTimeOffset(DateTime.SpecifyKind(date.Local, DateTimeKind.Local))
                    : null
            };
        }
        // InvalidDataException is the bounded reader refusing a sidecar over its size limit. It
        // isn't an IOException, and letting it out would end the whole scan over one file.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or System.Xml.XmlException or InvalidOperationException or InvalidDataException)
        {
            Log.LogDebug(ex, "Could not read catalog sidecar {Path}", sidecarPath);
            return new SidecarState(sidecarPath, null, null, []) { Unreadable = true };
        }
    }

    private static int? ReadRating(XDocument document)
        => XmpRating.Read(document, minRating: -1);

    private static IReadOnlyList<string> ReadTags(XDocument document)
        => WithPeople(
            document.Descendants()
                .Where(IsKeywordElement)
                .SelectMany(element => SplitTagValues(element.Value))
                .Select(NormalizeTagOrNull)
                .Where(tag => tag is not null)
                .Select(tag => tag!),
            PeopleRegions.Read(document));

    /// <summary>
    /// People named on face regions (Windows Live Photo Gallery, Lightroom, digiKam, face review)
    /// are found by a search for the name, as <c>person:</c> tags.
    /// </summary>
    private static IReadOnlyList<string> WithPeople(IEnumerable<string> tags, IEnumerable<PeopleRegion> people)
        => tags
            .Concat(PeopleRegions.PersonTags(people))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static IReadOnlyList<PeopleRegion> ReadEmbeddedPeople(string path)
        => ViewDecoder.ReadBatch([new BrowseFile(path, BrowseRead.People)])[0].People ?? [];

    private static bool IsKeywordElement(XElement element)
    {
        var name = element.Name.LocalName;
        if (name.Contains("keyword", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("subject", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("tag", StringComparison.OrdinalIgnoreCase))
        {
            return !element.Descendants().Any(child => child.Name.LocalName.Equals("li", StringComparison.OrdinalIgnoreCase));
        }

        return name.Equals("li", StringComparison.OrdinalIgnoreCase) &&
               element.Ancestors().Any(ancestor =>
                   ancestor.Name.LocalName.Contains("keyword", StringComparison.OrdinalIgnoreCase) ||
                   ancestor.Name.LocalName.Contains("subject", StringComparison.OrdinalIgnoreCase) ||
                   ancestor.Name.LocalName.Contains("tag", StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> SplitTagValues(string value)
        => (value ?? "")
            .Split(['\r', '\n', ',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(item => !string.IsNullOrWhiteSpace(item));

    private static string? NormalizeTagOrNull(string value)
    {
        if (!TagGraphService.TryNormalizeTag(value, out var normalized, out _))
            return null;
        return normalized;
    }

    private sealed record CatalogFileSummary(
        long SizeBytes,
        DateTimeOffset ModifiedUtc,
        string? SidecarPath,
        DateTimeOffset? SidecarModifiedUtc,
        bool PerceptualHashAttempted,
        bool HasStoredSize);

    internal readonly record struct CatalogSidecarFileSummary(string? Path, DateTimeOffset? ModifiedUtc);

    private enum CatalogFileChangeState
    {
        Changed,
        Unchanged,
        SidecarProbeDeferred
    }

    private sealed record CatalogCandidateFile(string Root, string Path);

    private sealed class CatalogRootScanStats
    {
        public int IndexedCount { get; set; }
        public int FailedCount { get; set; }
    }

    private Dictionary<string, CatalogFileSummary> LoadExistingState()
    {
        var map = new Dictionary<string, CatalogFileSummary>(StringComparer.OrdinalIgnoreCase);
        if (!_isAvailable) return map;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT source_path, size_bytes, modified_utc, sidecar_path, sidecar_modified_utc, perceptual_hash_state FROM catalog_assets;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var path = reader.GetString(0);
                var size = reader.GetInt64(1);
                var mtime = FromUnix(reader.GetInt64(2));
                var sidecarPath = reader.IsDBNull(3) ? null : reader.GetString(3);
                DateTimeOffset? sidecarModifiedUtc = reader.IsDBNull(4) ? null : FromUnix(reader.GetInt64(4));
                map[path] = new CatalogFileSummary(size, mtime, sidecarPath, sidecarModifiedUtc, reader.GetInt32(5) != 0, reader.GetInt32(5) == 2);
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            Log.LogWarning(ex, "Could not load existing catalog state for incremental rescan");
        }

        return map;
    }

    private IReadOnlyList<CatalogAssetRecord> LoadAllAssets(SqliteConnection conn)
    {
        var assets = new List<CatalogAssetRecord>();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, source_path, fingerprint, size_bytes, created_utc, modified_utc,
                       width, height, format, codec, rating, sidecar_path, sidecar_modified_utc, scanned_utc, palette,
                       gps_lat, gps_lon, captured_utc, camera_make, camera_model, lens_model, iso, focal_length, f_number, exposure_seconds, perceptual_hash
                FROM catalog_assets
                ORDER BY source_path COLLATE NOCASE;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var assetId = reader.GetInt64(0);
                var asset = ReadAssetRecord(reader);
                var tags = LoadTagsForAsset(conn, assetId);
                assets.Add(asset with { Tags = tags });
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            Log.LogWarning(ex, "Could not reload catalog assets after incremental rebuild");
        }
        return assets;
    }

    private static CatalogAssetRecord ReadAssetRecord(SqliteDataReader reader)
    {
        return new CatalogAssetRecord(
            SourcePath: reader.GetString(1),
            Fingerprint: reader.GetString(2),
            SizeBytes: reader.GetInt64(3),
            CreatedUtc: FromUnix(reader.GetInt64(4)),
            ModifiedUtc: FromUnix(reader.GetInt64(5)),
            Width: reader.GetInt32(6),
            Height: reader.GetInt32(7),
            Format: reader.GetString(8),
            Codec: reader.GetString(9),
            Rating: reader.IsDBNull(10) ? null : reader.GetInt32(10),
            Tags: [],
            SidecarPath: reader.IsDBNull(11) ? null : reader.GetString(11),
            SidecarModifiedUtc: reader.IsDBNull(12) ? null : FromUnix(reader.GetInt64(12)),
            ScannedUtc: FromUnix(reader.GetInt64(13)),
            Palette: reader.FieldCount > 14 && !reader.IsDBNull(14) ? reader.GetString(14) : null,
            Exif: ReadExifFacts(reader),
            PerceptualHash: ReadPerceptualHash(reader));
    }

    private static IReadOnlyList<string> LoadTagsForAsset(SqliteConnection conn, long assetId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT tag FROM catalog_tags WHERE asset_id = $id ORDER BY tag;";
        cmd.Parameters.AddWithValue("$id", assetId);
        var tags = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            tags.Add(reader.GetString(0));
        return tags;
    }

    private static DateTimeOffset ToOffset(DateTime utc)
    {
        var normalized = utc.Kind == DateTimeKind.Utc
            ? utc
            : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return new DateTimeOffset(normalized);
    }

    private static DateTimeOffset FromUnix(long seconds)
        => DateTimeOffset.FromUnixTimeSeconds(seconds);

    private sealed record SidecarState(
        string? Path,
        DateTimeOffset? ModifiedUtc,
        int? Rating,
        IReadOnlyList<string> Tags)
    {
        public (double Latitude, double Longitude)? Location { get; init; }

        public DateTimeOffset? Taken { get; init; }

        /// <summary>The sidecar exists but couldn't be read, so nothing is known about its marks.</summary>
        public bool Unreadable { get; init; }
    }
}
