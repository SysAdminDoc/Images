using System.Globalization;
using System.IO;
using System.Security;
using Images.Localization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;

namespace Images.Services;

public sealed record SemanticAssetEmbeddingInput(CatalogAssetRecord Asset);

public interface ISemanticEmbeddingProvider
{
    string ProviderId { get; }
    string ModelId { get; }
    int Dimensions { get; }
    string StatusText { get; }
    IReadOnlyList<float> EmbedImage(SemanticAssetEmbeddingInput input);
    IReadOnlyList<float> EmbedText(string query);
    string DescribeAsset(CatalogAssetRecord asset);

    /// <summary>The score a text match ranks and shows by, from the text-to-photo cosine.</summary>
    double TextMatchScore(double cosine) => cosine;
}

public sealed record SemanticSearchIndexResult(
    string? IndexPath,
    IReadOnlyList<string> Roots,
    int CatalogedCount,
    int IndexedCount,
    int FailedCount,
    DateTimeOffset IndexedUtc)
{
    /// <summary>Online-only photos the model didn't read. One indexed earlier keeps its place in the index.</summary>
    public int LeftInCloudCount { get; init; }
}

public sealed record SemanticSearchResult(
    string SourcePath,
    string FileName,
    string Folder,
    double Score,
    string MatchedText,
    string Fingerprint,
    string ModelId,
    string ProviderId,
    DateTimeOffset IndexedUtc);

public sealed record SemanticSearchStatus(
    string? IndexPath,
    bool IsAvailable,
    int IndexedCount,
    DateTimeOffset? LastIndexedUtc,
    string ProviderId,
    string ModelId,
    int Dimensions,
    string ProviderStatus,
    string? ProviderFallbackReason)
{
    /// <summary>Rows another model made. They're never searched, and a rebuild replaces them.</summary>
    public int OtherModelCount { get; init; }
}

public sealed class SemanticSearchService : IDisposable
{
    private const int CurrentSchemaVersion = 1;

    /// <summary>
    /// V120-05: upper bound on how many candidate vectors a single <see cref="Search"/> call
    /// scores. Search is a brute-force in-RAM cosine scan with no ANN index; for libraries below
    /// this ceiling the scan is exhaustive and top-k is exact. Above it the scan stops early and
    /// logs a notice, so a runaway library cannot make one query unbounded. This is the default; the
    /// user can choose another bound in Settings, and every search reads that choice.
    /// </summary>
    public const int DefaultMaxSearchCandidates = 50_000;

    public static IReadOnlyList<int> MaxSearchCandidateChoices { get; } =
        [10_000, 25_000, DefaultMaxSearchCandidates, 100_000, 250_000, 500_000];

    private static readonly ILogger Log = Images.Services.Log.Get(nameof(SemanticSearchService));
    private readonly string? _dbPath;
    private readonly string _connectionString;
    private readonly CatalogService _catalog;
    private readonly ISemanticEmbeddingProvider _provider;
    private readonly bool _ownsProvider;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SettingsService _settings;
    private readonly bool _isAvailable;
    private readonly string? _modelFallbackReason;

    public const string ClipModelChoice = "clip";
    public const string SigLipModelChoice = "siglip2";

    // In-memory vector cache. Every query previously re-read and re-scored the whole embedding
    // table (up to ~100 MB of blob I/O per search); instead the normalized vectors are loaded once
    // per index generation and reused until a Rebuild/Clear bumps the generation.
    private readonly object _cacheGate = new();
    private List<CachedVector>? _cachedVectors;
    private string? _cacheModelId;
    private string? _cacheProviderId;
    private int _cacheGeneration = -1;
    private int _generation;
    private int _cacheLoadCount;

    internal int CacheLoadCountForTests => Volatile.Read(ref _cacheLoadCount);

    private sealed record CachedVector(
        string SourcePath,
        string Fingerprint,
        string ModelId,
        string ProviderId,
        float[] Vector,
        string MatchedText,
        DateTimeOffset IndexedUtc);

    public SemanticSearchService()
        : this(null)
    {
    }

    public SemanticSearchService(
        string? dbPath,
        CatalogService? catalog = null,
        ISemanticEmbeddingProvider? provider = null,
        Func<DateTimeOffset>? clock = null,
        Func<(ISemanticEmbeddingProvider? Provider, string? FallbackReason)>? clipProviderFactory = null,
        SettingsService? settings = null)
    {
        _dbPath = string.IsNullOrWhiteSpace(dbPath)
            ? CreateDefaultPath()
            : Path.GetFullPath(dbPath);
        _catalog = catalog ?? new CatalogService();
        _settings = settings ?? SettingsService.Instance;
        var clipProvider = provider is null
            ? (clipProviderFactory?.Invoke() ?? TryCreateChosenProvider(_settings, out _modelFallbackReason))
            : (provider, null);
        _provider = clipProvider.Provider ?? new DeterministicSemanticEmbeddingProvider();
        _ownsProvider = provider is null;
        ClipFallbackReason = _provider is DeterministicSemanticEmbeddingProvider
            ? (clipProvider.FallbackReason ?? "CLIP models not available; using deterministic metadata embeddings.")
            : null;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);

        if (string.IsNullOrWhiteSpace(_dbPath))
        {
            _connectionString = "";
            _isAvailable = false;
            return;
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            DefaultTimeout = 5
        }.ToString();
        _isAvailable = TryEnsureSchema(_dbPath);
    }

    public string? IndexPath => _dbPath;
    public bool IsAvailable => _isAvailable;
    public ISemanticEmbeddingProvider Provider => _provider;
    public CatalogService Catalog => _catalog;
    internal string ConnectionStringForTests => _connectionString;

    public string? ClipFallbackReason { get; }

    /// <summary>Why the model in use isn't the one chosen in the Semantic Search window, or null.</summary>
    public string? FallbackReason => _modelFallbackReason is null
        ? ClipFallbackReason
        : ClipFallbackReason is null ? _modelFallbackReason : $"{_modelFallbackReason} {ClipFallbackReason}";

    public static string GetChosenModel(SettingsService settings)
        => string.Equals(settings.GetString(Keys.SemanticSearchModel), SigLipModelChoice, StringComparison.Ordinal)
            ? SigLipModelChoice
            : ClipModelChoice;

    public static int GetMaxSearchCandidates(SettingsService settings)
        => settings.GetInt(Keys.SemanticSearchMaxCandidates, DefaultMaxSearchCandidates) is > 0 and var saved
            ? saved
            : DefaultMaxSearchCandidates;

    public SemanticSearchIndexResult Rebuild(
        IEnumerable<string> roots,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var indexedUtc = _clock();
        var rootList = NormalizeRoots(roots).ToArray();
        if (!_isAvailable || rootList.Length == 0)
            return new SemanticSearchIndexResult(_dbPath, rootList, 0, 0, 0, indexedUtc);

        var catalogResult = _catalog.Rebuild(rootList, cancellationToken);
        var earlier = EarlierRows();
        var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new List<SemanticIndexRow>();
        var leftInCloud = 0;
        var failed = 0;
        var finished = false;
        try
        {
            foreach (var asset in catalogResult.Assets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var text = _provider.DescribeAsset(asset);
                var stored = earlier.TryGetValue(asset.SourcePath, out var row) && row.Vector.Length == _provider.Dimensions
                    ? row
                    : null;

                // Nothing about the photo changed since this model read it, so its row stands. A
                // photo in a folder that is offline right now is kept the same way.
                if (stored is not null &&
                    string.Equals(stored.Fingerprint, asset.Fingerprint, StringComparison.Ordinal) &&
                    string.Equals(stored.MatchedText, text, StringComparison.Ordinal))
                {
                    kept.Add(asset.SourcePath);
                    continue;
                }

                float[]? vector = null;
                try
                {
                    var made = Normalize(_provider.EmbedImage(new SemanticAssetEmbeddingInput(asset)));
                    if (made.Length == _provider.Dimensions && !IsZeroVector(made))
                        vector = made;
                    else if (CloudFileState.IsOnlineOnly(asset.SourcePath))
                        leftInCloud++; // A provider that reads the picture leaves an online-only one alone.
                    else
                        failed++;
                }
                catch (Exception ex) when (IsRecoverableSemanticFailure(ex))
                {
                    failed++;
                    Log.LogDebug(ex, "Could not embed semantic asset {Path}", asset.SourcePath);
                }

                // A photo the model couldn't read this time keeps the row it had.
                if (vector is null)
                {
                    if (stored is not null)
                        kept.Add(asset.SourcePath);
                    continue;
                }

                pending.Add(new SemanticIndexRow(
                    asset.SourcePath,
                    asset.Fingerprint,
                    _provider.ModelId,
                    _provider.ProviderId,
                    _provider.Dimensions,
                    vector,
                    text,
                    indexedUtc));
                kept.Add(asset.SourcePath);
                if (pending.Count >= RebuildBatchSize)
                    WriteRows(pending);
            }

            finished = true;
        }
        finally
        {
            // A run that is canceled or fails partway keeps the photos it had finished.
            if (!finished)
                TryWriteRows(pending);
        }

        if (failed > 0)
            Log.LogWarning("The search index could not read {Failed} photos; each keeps the row it had", failed);

        using var conn = Open();
        using var tx = conn.BeginTransaction();
        foreach (var row in pending)
            UpsertRow(conn, tx, row);
        RemoveRowsOutside(conn, tx, kept);
        using (var clearRoots = conn.CreateCommand())
        {
            clearRoots.Transaction = tx;
            clearRoots.CommandText = "DELETE FROM semantic_roots;";
            clearRoots.ExecuteNonQuery();
        }
        foreach (var root in rootList)
            UpsertRoot(conn, tx, root, indexedUtc, kept.Count, catalogResult.FailedCount + failed);
        tx.Commit();
        Interlocked.Increment(ref _generation);

        return new SemanticSearchIndexResult(
            _dbPath,
            rootList,
            catalogResult.IndexedCount,
            kept.Count,
            catalogResult.FailedCount + failed,
            indexedUtc)
        {
            LeftInCloudCount = leftInCloud
        };
    }

    private const int RebuildBatchSize = 64;

    private Dictionary<string, CachedVector> EarlierRows()
    {
        var rows = new Dictionary<string, CachedVector>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in EnsureVectorCache())
            rows.TryAdd(entry.SourcePath, entry);
        return rows;
    }

    private void WriteRows(List<SemanticIndexRow> rows)
    {
        if (rows.Count == 0)
            return;

        using var conn = Open();
        using var tx = conn.BeginTransaction();
        foreach (var row in rows)
            UpsertRow(conn, tx, row);
        tx.Commit();
        rows.Clear();
        Interlocked.Increment(ref _generation);
    }

    private void TryWriteRows(List<SemanticIndexRow> rows)
    {
        try
        {
            WriteRows(rows);
        }
        catch (Exception ex) when (IsRecoverableSemanticFailure(ex))
        {
            Log.LogWarning(ex, "Could not keep {Count} finished rows of an interrupted index rebuild", rows.Count);
        }
    }

    // Drops what a finished rebuild didn't keep: photos that left the catalog, and rows made by
    // another model.
    private void RemoveRowsOutside(SqliteConnection conn, SqliteTransaction tx, HashSet<string> kept)
    {
        var stale = new List<string>();
        using (var read = conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT source_path, model_id, provider_id FROM semantic_assets;";
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                var path = reader.GetString(0);
                if (!kept.Contains(path) ||
                    !string.Equals(reader.GetString(1), _provider.ModelId, StringComparison.Ordinal) ||
                    !string.Equals(reader.GetString(2), _provider.ProviderId, StringComparison.Ordinal))
                {
                    stale.Add(path);
                }
            }
        }

        if (stale.Count == 0)
            return;

        using var delete = conn.CreateCommand();
        delete.Transaction = tx;
        delete.CommandText = "DELETE FROM semantic_assets WHERE source_path = $path;";
        var parameter = delete.Parameters.Add("$path", SqliteType.Text);
        foreach (var path in stale)
        {
            parameter.Value = path;
            delete.ExecuteNonQuery();
        }
    }

    /// <param name="maxCandidates">Overrides the bound from Settings when it is above zero.</param>
    public IReadOnlyList<SemanticSearchResult> Search(
        string query,
        int limit = 50,
        string? folderFilter = null,
        CancellationToken cancellationToken = default,
        int maxCandidates = 0)
    {
        if (!_isAvailable || string.IsNullOrWhiteSpace(query))
            return [];

        try
        {
            var queryVector = Normalize(_provider.EmbedText(query));
            if (queryVector.Length != _provider.Dimensions || IsZeroVector(queryVector))
                return [];

            return Rank(queryVector, limit, folderFilter, cancellationToken, maxCandidates, excludePath: null, _provider.TextMatchScore);
        }
        catch (Exception ex) when (IsRecoverableSemanticFailure(ex))
        {
            Log.LogWarning(ex, "Semantic search failed");
            return [];
        }
    }

    /// <summary>
    /// Photos that look like the one at <paramref name="sourcePath"/>, best first, without the photo
    /// itself. An indexed photo uses its stored vector, so the model doesn't run again. Any other
    /// photo is embedded once and kept in the index. Null when the photo can't be read.
    /// </summary>
    public IReadOnlyList<SemanticSearchResult>? SearchSimilar(
        string sourcePath,
        int limit = 50,
        string? folderFilter = null,
        CancellationToken cancellationToken = default,
        int maxCandidates = 0)
    {
        if (!_isAvailable || string.IsNullOrWhiteSpace(sourcePath))
            return null;

        try
        {
            var fullPath = Path.GetFullPath(sourcePath);
            var vector = FindIndexedVector(fullPath) ?? EmbedAndKeep(fullPath, cancellationToken);
            return vector is null
                ? null
                : Rank(vector, limit, folderFilter, cancellationToken, maxCandidates, excludePath: fullPath);
        }
        catch (Exception ex) when (IsRecoverableSemanticFailure(ex))
        {
            Log.LogWarning(ex, "Similar-photo search failed for {Path}", sourcePath);
            return null;
        }
    }

    private float[]? FindIndexedVector(string fullPath)
        => EnsureVectorCache().FirstOrDefault(entry => string.Equals(entry.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase))?.Vector;

    private float[]? EmbedAndKeep(string fullPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(fullPath))
            return null;

        var asset = _catalog.GetByPath(fullPath) ?? _catalog.ReadFileAsset(fullPath, cancellationToken);
        var vector = Normalize(_provider.EmbedImage(new SemanticAssetEmbeddingInput(asset)));
        if (vector.Length != _provider.Dimensions || IsZeroVector(vector))
            return null;

        using (var conn = Open())
        using (var tx = conn.BeginTransaction())
        {
            UpsertRow(conn, tx, new SemanticIndexRow(
                fullPath,
                asset.Fingerprint,
                _provider.ModelId,
                _provider.ProviderId,
                _provider.Dimensions,
                vector,
                _provider.DescribeAsset(asset),
                _clock()));
            tx.Commit();
        }

        Interlocked.Increment(ref _generation);
        return vector;
    }

    private IReadOnlyList<SemanticSearchResult> Rank(
        float[] queryVector,
        int limit,
        string? folderFilter,
        CancellationToken cancellationToken,
        int maxCandidates,
        string? excludePath,
        Func<double, double>? scoreFor = null)
    {
        {
            var normalizedFilter = NormalizeFolderFilter(folderFilter);
            limit = Math.Clamp(limit, 1, 500);
            var ceiling = maxCandidates > 0 ? maxCandidates : GetMaxSearchCandidates(_settings);
            var results = new List<SemanticSearchResult>();
            var scored = 0;
            var capped = false;

            foreach (var entry in EnsureVectorCache())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsWithinFolderFilter(entry.SourcePath, normalizedFilter))
                    continue;

                if (entry.Vector.Length != queryVector.Length)
                    continue;

                if (excludePath is not null && string.Equals(entry.SourcePath, excludePath, StringComparison.OrdinalIgnoreCase))
                    continue;

                // Dependency-free early-out: bound the number of cosine products a single query
                // performs. Exhaustive (exact) below the ceiling; approximate above it.
                if (scored >= ceiling)
                {
                    capped = true;
                    break;
                }
                scored++;

                var cosine = Dot(queryVector, entry.Vector);
                var score = scoreFor is null ? cosine : scoreFor(cosine);
                if (score <= 0)
                    continue;

                results.Add(new SemanticSearchResult(
                    entry.SourcePath,
                    Path.GetFileName(entry.SourcePath),
                    Path.GetDirectoryName(entry.SourcePath) ?? "",
                    score,
                    entry.MatchedText,
                    entry.Fingerprint,
                    entry.ModelId,
                    entry.ProviderId,
                    entry.IndexedUtc));
            }

            if (capped)
            {
                Log.LogWarning(
                    "Semantic search scored the first {Ceiling} candidate vectors and stopped; results may be approximate for very large libraries.",
                    ceiling);
            }

            return results
                .OrderByDescending(result => result.Score)
                .ThenBy(result => result.FileName, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .ToArray();
        }
    }

    // Loads the model/provider's vectors from SQLite once per index generation. A repeat query on
    // an unchanged index returns the cached list without touching the database again.
    private IReadOnlyList<CachedVector> EnsureVectorCache()
    {
        var generation = Volatile.Read(ref _generation);
        var modelId = _provider.ModelId;
        var providerId = _provider.ProviderId;

        lock (_cacheGate)
        {
            if (_cachedVectors is not null &&
                _cacheGeneration == generation &&
                string.Equals(_cacheModelId, modelId, StringComparison.Ordinal) &&
                string.Equals(_cacheProviderId, providerId, StringComparison.Ordinal))
            {
                return _cachedVectors;
            }

            var vectors = new List<CachedVector>();
            using (var conn = Open())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT source_path, fingerprint, model_id, provider_id, dimensions,
                           embedding, matched_text, indexed_utc
                    FROM semantic_assets
                    WHERE model_id = $model AND provider_id = $provider;
                    """;
                cmd.Parameters.AddWithValue("$model", modelId);
                cmd.Parameters.AddWithValue("$provider", providerId);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    vectors.Add(new CachedVector(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        ReadVector((byte[])reader["embedding"], reader.GetInt32(4)),
                        reader.GetString(6),
                        FromUnix(reader.GetInt64(7))));
                }
            }

            Interlocked.Increment(ref _cacheLoadCount);
            _cachedVectors = vectors;
            _cacheGeneration = generation;
            _cacheModelId = modelId;
            _cacheProviderId = providerId;
            return vectors;
        }
    }

    public SemanticSearchStatus GetStatus()
    {
        if (!_isAvailable)
        {
            return new SemanticSearchStatus(
                _dbPath,
                false,
                0,
                null,
                _provider.ProviderId,
                _provider.ModelId,
                _provider.Dimensions,
                _provider.StatusText,
                FallbackReason);
        }

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT SUM(model_id = $model AND provider_id = $provider),
                       MAX(CASE WHEN model_id = $model AND provider_id = $provider THEN indexed_utc END),
                       SUM(model_id <> $model OR provider_id <> $provider)
                FROM semantic_assets;
                """;
            cmd.Parameters.AddWithValue("$model", _provider.ModelId);
            cmd.Parameters.AddWithValue("$provider", _provider.ProviderId);
            using var reader = cmd.ExecuteReader();
            var count = 0;
            var otherCount = 0;
            DateTimeOffset? indexedUtc = null;
            if (reader.Read())
            {
                count = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
                if (!reader.IsDBNull(1))
                    indexedUtc = FromUnix(reader.GetInt64(1));
                otherCount = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
            }

            return new SemanticSearchStatus(
                _dbPath,
                true,
                count,
                indexedUtc,
                _provider.ProviderId,
                _provider.ModelId,
                _provider.Dimensions,
                _provider.StatusText,
                FallbackReason)
            {
                OtherModelCount = otherCount
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or NotSupportedException or SqliteException)
        {
            Log.LogWarning(ex, "Semantic search status failed");
            return new SemanticSearchStatus(_dbPath, false, 0, null, _provider.ProviderId, _provider.ModelId, _provider.Dimensions, _provider.StatusText, ClipFallbackReason);
        }
    }

    public bool Clear()
    {
        if (!_isAvailable)
            return false;

        try
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            ClearIndex(conn, tx);
            tx.Commit();
            Interlocked.Increment(ref _generation);
            return true;
        }
        catch (Exception ex) when (IsRecoverableSemanticFailure(ex))
        {
            Log.LogWarning(ex, "Semantic search index clear failed");
            return false;
        }
    }

    internal static string? DefaultIndexPath => CreateDefaultPath();

    /// <summary>
    /// Points a moved library folder at its new location in the catalog and in this index, so no
    /// photo is read or embedded again.
    /// </summary>
    public CatalogRelinkResult RelinkRoot(string oldRoot, string newRoot, CancellationToken cancellationToken = default)
    {
        var result = _catalog.RelinkRoot(oldRoot, newRoot, cancellationToken);
        if (result.Succeeded && _isAvailable)
        {
            RelinkIndexRows(_dbPath, result.FromRoot!, result.ToRoot!);
            Interlocked.Increment(ref _generation);
        }

        return result;
    }

    /// <summary>
    /// Moves the index rows under <paramref name="from"/> to <paramref name="to"/>. A row it can't move
    /// is only embedded again by the next index run, so a failure is logged, not raised.
    /// </summary>
    internal static int RelinkIndexRows(string? dbPath, string from, string to)
    {
        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
            return 0;

        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWrite,
                Cache = SqliteCacheMode.Private,
                DefaultTimeout = 5
            }.ToString();
            using var conn = SqliteConnectionPolicy.Open(connectionString);
            using var tx = conn.BeginTransaction();
            var moved = CatalogService.RelinkPathColumn(conn, tx, "semantic_assets", "source_path", from, to);
            CatalogService.RelinkPathColumn(conn, tx, "semantic_roots", "root_path", from, to);
            tx.Commit();
            return moved;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.LogWarning(ex, "Could not move the search index rows under {Root}; the next index run embeds them again", from);
            return 0;
        }
    }

    private static string? CreateDefaultPath()
    {
        var directory = AppStorage.TryGetAppDirectory();
        return directory is null ? null : Path.Combine(directory, "semantic-index.db");
    }

    private bool TryEnsureSchema(string dbPath)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
            EnsureSchema();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException or SqliteException)
        {
            Log.LogWarning(ex, "semantic-index.db unavailable; semantic search disabled for this session");
            return false;
        }
    }

    private void EnsureSchema()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA busy_timeout = 5000;
            PRAGMA journal_mode = WAL;
            """;
        cmd.ExecuteNonQuery();

        cmd.CommandText = "PRAGMA user_version;";
        var current = Convert.ToInt32(cmd.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture);
        if (current < 1)
            Migrate_0_to_1(conn);

        cmd.CommandText = $"PRAGMA user_version = {CurrentSchemaVersion};";
        cmd.ExecuteNonQuery();
    }

    private static void Migrate_0_to_1(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS semantic_assets (
                source_path  TEXT PRIMARY KEY NOT NULL COLLATE NOCASE,
                fingerprint  TEXT NOT NULL,
                model_id     TEXT NOT NULL,
                provider_id  TEXT NOT NULL,
                dimensions   INTEGER NOT NULL,
                embedding    BLOB NOT NULL,
                matched_text TEXT NOT NULL,
                indexed_utc  INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_semantic_assets_model ON semantic_assets(model_id, provider_id);
            CREATE INDEX IF NOT EXISTS ix_semantic_assets_indexed ON semantic_assets(indexed_utc DESC);

            CREATE TABLE IF NOT EXISTS semantic_roots (
                root_path        TEXT PRIMARY KEY NOT NULL COLLATE NOCASE,
                last_indexed_utc INTEGER NOT NULL,
                indexed_count    INTEGER NOT NULL,
                failed_count     INTEGER NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    private SqliteConnection Open()
        => SqliteConnectionPolicy.Open(_connectionString);

    private static void ClearIndex(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM semantic_assets;
            DELETE FROM semantic_roots;
            """;
        cmd.ExecuteNonQuery();
    }

    private static void UpsertRow(SqliteConnection conn, SqliteTransaction tx, SemanticIndexRow row)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO semantic_assets (
                source_path, fingerprint, model_id, provider_id, dimensions,
                embedding, matched_text, indexed_utc
            )
            VALUES (
                $path, $fingerprint, $model, $provider, $dimensions,
                $embedding, $matched, $indexed
            )
            ON CONFLICT(source_path) DO UPDATE SET
                fingerprint = excluded.fingerprint,
                model_id = excluded.model_id,
                provider_id = excluded.provider_id,
                dimensions = excluded.dimensions,
                embedding = excluded.embedding,
                matched_text = excluded.matched_text,
                indexed_utc = excluded.indexed_utc;
            """;
        cmd.Parameters.AddWithValue("$path", row.SourcePath);
        cmd.Parameters.AddWithValue("$fingerprint", row.Fingerprint);
        cmd.Parameters.AddWithValue("$model", row.ModelId);
        cmd.Parameters.AddWithValue("$provider", row.ProviderId);
        cmd.Parameters.AddWithValue("$dimensions", row.Dimensions);
        cmd.Parameters.Add("$embedding", SqliteType.Blob).Value = WriteVector(row.Vector);
        cmd.Parameters.AddWithValue("$matched", row.MatchedText);
        cmd.Parameters.AddWithValue("$indexed", row.IndexedUtc.ToUnixTimeSeconds());
        cmd.ExecuteNonQuery();
    }

    private static void UpsertRoot(
        SqliteConnection conn,
        SqliteTransaction tx,
        string root,
        DateTimeOffset indexedUtc,
        int indexedCount,
        int failedCount)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO semantic_roots (root_path, last_indexed_utc, indexed_count, failed_count)
            VALUES ($root, $indexed, $count, $failed)
            ON CONFLICT(root_path) DO UPDATE SET
                last_indexed_utc = excluded.last_indexed_utc,
                indexed_count = excluded.indexed_count,
                failed_count = excluded.failed_count;
            """;
        cmd.Parameters.AddWithValue("$root", root);
        cmd.Parameters.AddWithValue("$indexed", indexedUtc.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$count", indexedCount);
        cmd.Parameters.AddWithValue("$failed", failedCount);
        cmd.ExecuteNonQuery();
    }

    private IReadOnlyList<string> NormalizeRoots(IEnumerable<string> roots)
    {
        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? registered = null;
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
                continue;

            try
            {
                var fullPath = Path.GetFullPath(root);
                if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
                {
                    // A library folder that can't be reached right now stays in the list, so the
                    // catalog marks it offline and keeps its rows. Leaving it out would tell the
                    // catalog nobody wants it any more. A path that was never a library folder is
                    // still dropped.
                    registered ??= _catalog.GetRoots()
                        .Select(known => Path.TrimEndingDirectorySeparator(known.RootPath))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (!registered.Contains(Path.TrimEndingDirectorySeparator(fullPath)))
                        continue;
                }

                if (seen.Add(fullPath))
                    normalized.Add(fullPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }

        return normalized;
    }

    /// <summary>V40-23: catalogued pictures whose color layout is closest to a sketch, best first.</summary>
    public IReadOnlyList<SemanticSearchResult> SearchBySketch(IReadOnlyList<SketchColor?> sketch, string? folderFilter = null, int limit = 50)
    {
        var filter = NormalizeFolderFilter(folderFilter);
        var grids = _catalog.GetColorGrids().Where(entry => IsWithinFolderFilter(entry.Path, filter));
        return SketchSearchService.Rank(sketch, grids, limit)
            .Select(match => new SemanticSearchResult(
                match.Path,
                Path.GetFileName(match.Path),
                Path.GetDirectoryName(match.Path) ?? "",
                match.Similarity,
                Strings.SketchSearchMatched,
                Fingerprint: "",
                ModelId: "sketch",
                ProviderId: "sketch",
                IndexedUtc: DateTimeOffset.MinValue))
            .ToList();
    }

    private static string? NormalizeFolderFilter(string? folderFilter)
    {
        if (string.IsNullOrWhiteSpace(folderFilter))
            return null;

        try
        {
            return Path.GetFullPath(folderFilter);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsWithinFolderFilter(string sourcePath, string? normalizedFilter)
    {
        if (string.IsNullOrWhiteSpace(normalizedFilter))
            return true;

        try
        {
            var fullPath = Path.GetFullPath(sourcePath);
            return fullPath.Equals(normalizedFilter, StringComparison.OrdinalIgnoreCase) ||
                   fullPath.StartsWith(
                       normalizedFilter.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar,
                       StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static float[] Normalize(IReadOnlyList<float> vector)
    {
        if (vector.Count == 0)
            return [];

        double sum = 0;
        foreach (var value in vector)
            sum += value * value;

        if (sum <= 0)
            return vector.ToArray();

        var scale = 1.0 / Math.Sqrt(sum);
        var normalized = new float[vector.Count];
        for (var i = 0; i < vector.Count; i++)
            normalized[i] = (float)(vector[i] * scale);
        return normalized;
    }

    private static bool IsZeroVector(IReadOnlyList<float> vector)
        => vector.All(value => Math.Abs(value) < 0.000001f);

    private static bool IsRecoverableSemanticFailure(Exception ex)
        => ex is IOException
            or UnauthorizedAccessException
            or SecurityException
            or ArgumentException
            or InvalidOperationException
            or NotSupportedException
            or SqliteException
            or OnnxRuntimeException;

    private static double Dot(IReadOnlyList<float> left, IReadOnlyList<float> right)
    {
        var sum = 0.0;
        var count = Math.Min(left.Count, right.Count);
        for (var i = 0; i < count; i++)
            sum += left[i] * right[i];
        return sum;
    }

    private static byte[] WriteVector(IReadOnlyList<float> vector)
    {
        var bytes = new byte[vector.Count * sizeof(float)];
        var copy = vector.ToArray();
        Buffer.BlockCopy(copy, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static float[] ReadVector(byte[] bytes, int dimensions)
    {
        if (bytes.Length != dimensions * sizeof(float))
            return [];

        var vector = new float[dimensions];
        Buffer.BlockCopy(bytes, 0, vector, 0, bytes.Length);
        return vector;
    }

    private static DateTimeOffset FromUnix(long seconds)
        => DateTimeOffset.FromUnixTimeSeconds(seconds);

    private sealed record SemanticIndexRow(
        string SourcePath,
        string Fingerprint,
        string ModelId,
        string ProviderId,
        int Dimensions,
        IReadOnlyList<float> Vector,
        string MatchedText,
        DateTimeOffset IndexedUtc);

    // SigLIP 2 when it's chosen and its files are ready, CLIP otherwise.
    private static (ISemanticEmbeddingProvider? Provider, string? FallbackReason) TryCreateChosenProvider(
        SettingsService settings,
        out string? modelFallbackReason)
    {
        modelFallbackReason = null;
        if (GetChosenModel(settings) == SigLipModelChoice)
        {
            if (SigLipEmbeddingProvider.TryCreate() is { } siglip)
                return (siglip, null);

            modelFallbackReason = Strings.SemanticSearchSigLipNotReady;
            Log.LogWarning("SigLIP 2 is chosen for semantic search but isn't ready; trying CLIP");
        }

        return TryCreateClipProvider();
    }

    private static (ISemanticEmbeddingProvider? Provider, string? FallbackReason) TryCreateClipProvider()
    {
        try
        {
            var provider = ClipEmbeddingProvider.TryCreate();
            if (provider is null)
            {
                var fallbackReason = "CLIP model files not ready or ONNX session creation failed.";
                Log.LogWarning("Semantic search falling back to deterministic embeddings: {Reason}", fallbackReason);
                return (null, fallbackReason);
            }

            return (provider, null);
        }
        catch (Exception ex)
        {
            var fallbackReason = $"CLIP provider creation failed: {ex.Message}";
            Log.LogWarning(ex, "Semantic search falling back to deterministic embeddings: {Reason}", fallbackReason);
            return (null, fallbackReason);
        }
    }

    /// <summary>
    /// Releases the embedding provider when this service created it. The CLIP
    /// provider holds two native ONNX sessions (~600 MB); leaving them to the
    /// finalizer stacks native memory on every Semantic Search window open.
    /// </summary>
    public void Dispose()
    {
        if (_ownsProvider && _provider is IDisposable disposable)
            disposable.Dispose();
    }
}

public sealed class DeterministicSemanticEmbeddingProvider : ISemanticEmbeddingProvider
{
    private const int VectorDimensions = 64;
    private static readonly IReadOnlyDictionary<string, string[]> Synonyms = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["photo"] = ["image", "picture", "pic"],
        ["image"] = ["photo", "picture", "pic"],
        ["landscape"] = ["wide", "horizontal"],
        ["horizontal"] = ["wide", "landscape"],
        ["portrait"] = ["vertical", "tall"],
        ["vertical"] = ["portrait", "tall"],
        ["square"] = ["even"],
        ["receipt"] = ["invoice", "paper", "document"],
        ["document"] = ["paper", "receipt", "scan"],
        ["transparent"] = ["alpha"],
        ["png"] = ["transparent", "lossless"],
        ["jpg"] = ["jpeg", "photo"],
        ["jpeg"] = ["jpg", "photo"],
        ["webp"] = ["web"],
        ["gif"] = ["animation", "animated"],
    };

    public string ProviderId => "deterministic-local-metadata";
    public string ModelId => "deterministic-local-v1";
    public int Dimensions => VectorDimensions;
    public string StatusText => "Deterministic local metadata embeddings; no model download or inference runtime is used.";

    public IReadOnlyList<float> EmbedImage(SemanticAssetEmbeddingInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var asset = input.Asset;
        var tokens = new List<WeightedToken>();
        AddTextTokens(tokens, Path.GetFileNameWithoutExtension(asset.SourcePath), 3.0f);
        AddTextTokens(tokens, Path.GetDirectoryName(asset.SourcePath) ?? "", 1.0f);
        AddToken(tokens, asset.Format.ToLowerInvariant(), 2.5f);
        AddToken(tokens, asset.Codec.ToLowerInvariant(), 1.5f);
        AddToken(tokens, OrientationWord(asset), 2.0f);
        AddToken(tokens, $"rating-{asset.Rating}", asset.Rating is null ? 0.0f : 1.5f);
        foreach (var tag in asset.Tags)
            AddTextTokens(tokens, tag, 3.0f);

        return BuildVector(tokens);
    }

    public IReadOnlyList<float> EmbedText(string query)
    {
        var tokens = new List<WeightedToken>();
        AddTextTokens(tokens, query, 3.0f);
        return BuildVector(tokens);
    }

    public string DescribeAsset(CatalogAssetRecord asset)
    {
        var parts = new List<string>
        {
            Path.GetFileNameWithoutExtension(asset.SourcePath),
            asset.Format,
            OrientationWord(asset)
        };
        parts.AddRange(asset.Tags);
        if (asset.Rating is not null)
            parts.Add($"rating-{asset.Rating}");
        return string.Join(" ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    // Documents are cataloged without a size.
    private static string OrientationWord(CatalogAssetRecord asset)
        => asset.Width <= 0 || asset.Height <= 0 ? ""
            : asset.Width > asset.Height ? "landscape"
            : asset.Height > asset.Width ? "portrait"
            : "square";

    private static void AddTextTokens(List<WeightedToken> tokens, string text, float weight)
    {
        foreach (var token in Tokenize(text))
            AddToken(tokens, token, weight);
    }

    private static void AddToken(List<WeightedToken> tokens, string token, float weight)
    {
        if (string.IsNullOrWhiteSpace(token) || weight <= 0)
            return;

        tokens.Add(new WeightedToken(token, weight));
        if (Synonyms.TryGetValue(token, out var synonyms))
        {
            foreach (var synonym in synonyms)
                tokens.Add(new WeightedToken(synonym, weight * 0.65f));
        }
    }

    private static IEnumerable<string> Tokenize(string text)
    {
        var buffer = new List<char>();
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buffer.Add(char.ToLowerInvariant(ch));
                continue;
            }

            if (buffer.Count > 0)
            {
                yield return new string(buffer.ToArray());
                buffer.Clear();
            }
        }

        if (buffer.Count > 0)
            yield return new string(buffer.ToArray());
    }

    private static IReadOnlyList<float> BuildVector(IEnumerable<WeightedToken> tokens)
    {
        var vector = new float[VectorDimensions];
        foreach (var token in tokens)
        {
            var hash = StableHash(token.Token);
            var index = (int)(hash % VectorDimensions);
            var sign = (hash & 0x80000000) == 0 ? 1.0f : -1.0f;
            vector[index] += token.Weight * sign;
        }

        return vector;
    }

    private static uint StableHash(string value)
    {
        const uint offset = 2166136261;
        const uint prime = 16777619;
        var hash = offset;
        foreach (var ch in value)
        {
            hash ^= ch;
            hash *= prime;
        }

        return hash;
    }

    private readonly record struct WeightedToken(string Token, float Weight);
}
