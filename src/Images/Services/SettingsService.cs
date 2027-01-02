using System.IO;
using System.Text.Json;
using Images.Localization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// V20-02: persistent settings + recent-folders MRU + hotkey overrides backed by SQLite at
/// <c>%LOCALAPPDATA%\Images\settings.db</c>. Per SCH-01 / SCH-03 the DB is a cache, not a source
/// of truth — on corruption we quarantine and start fresh. Schema migrations hop via
/// <c>PRAGMA user_version</c>; each bump adds one migration method.
///
/// Deliberately NO EF Core here — single-assembly viewer, a key/value table + two small
/// relations don't warrant the dep. Direct ADO.NET via Microsoft.Data.Sqlite is enough.
/// </summary>
public sealed class SettingsService
{
    private const int CurrentSchemaVersion = 1;
    private readonly string _connectionString;
    private readonly ILogger _log = Log.For<SettingsService>();
    private bool _isAvailable;

    public static readonly SettingsService Instance = CreateDefault();

    private SettingsService()
    {
        _connectionString = string.Empty;
        _isAvailable = false;
    }

    private static SettingsService CreateDefault()
        => CreateDefault(() => AppStorage.TryGetAppDirectory());

    internal static SettingsService CreateDefault(Func<string?> getAppDirectory)
    {
        ArgumentNullException.ThrowIfNull(getAppDirectory);

        try
        {
            var dir = getAppDirectory();
            return dir is null
                ? new SettingsService()
                : new SettingsService(Path.Combine(dir, "settings.db"));
        }
        catch
        {
            return new SettingsService();
        }
    }

    public SettingsService(string dbPath)
    {
        _connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private,
                DefaultTimeout = 5,
            }.ToString();

        _isAvailable = TryEnsureSchema(dbPath);
    }

    internal string ConnectionStringForTests => _connectionString;

    private bool TryEnsureSchema(string dbPath)
    {
        try
        {
            EnsureSchema();
            return true;
        }
        catch (Exception ex) when (IsRecoverableStorageFailure(ex))
        {
            // Busy, locked, out of disk space or unreadable right now. The file may be perfectly
            // good, so it stays where it is and this session runs on defaults.
            if (!IsDamaged(ex))
            {
                _log.LogError(ex, "settings.db could not be opened; leaving it alone and running on defaults for this session");
                return false;
            }

            // SQLite says the file itself is damaged. Set it aside and start fresh. SCH-01:
            // sidecars are authoritative; losing the settings cache is recoverable.
            _log.LogError(ex, "settings.db is damaged; setting it aside and starting fresh");
            if (!TryQuarantineAndReset(dbPath))
                return false;
        }

        try
        {
            EnsureSchema();
            return true;
        }
        catch (Exception ex) when (IsRecoverableStorageFailure(ex))
        {
            _log.LogError(ex, "settings.db unavailable after reset — disabling persistent settings for this session");
            return false;
        }
    }

    private static bool TryQuarantineAndReset(string dbPath)
    {
        SqliteConnection.ClearAllPools();

        if (!File.Exists(dbPath)) return true;
        var quarantinePath = dbPath + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff") + "-" + Guid.NewGuid().ToString("N");
        try
        {
            File.Move(dbPath, quarantinePath);
            TryDeleteSqliteSidecar(dbPath + "-wal");
            TryDeleteSqliteSidecar(dbPath + "-shm");
            SqliteConnection.ClearAllPools();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteSqliteSidecar(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup; a later successful open will reconcile SQLite sidecars.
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
        var current = Convert.ToInt32(cmd.ExecuteScalar() ?? 0);

        // Hop migrations, never jump — SCH-04.
        if (current < 1) Migrate_0_to_1(conn);

        // A file written by a newer build keeps its own version number.
        if (current >= CurrentSchemaVersion)
            return;

        cmd.CommandText = $"PRAGMA user_version = {CurrentSchemaVersion};";
        cmd.ExecuteNonQuery();
    }

    private static void Migrate_0_to_1(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS settings (
                key   TEXT PRIMARY KEY NOT NULL,
                value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS recent_folders (
                path        TEXT PRIMARY KEY NOT NULL,
                last_opened INTEGER NOT NULL  -- unix seconds
            );
            CREATE INDEX IF NOT EXISTS ix_recent_folders_opened ON recent_folders(last_opened DESC);
            CREATE TABLE IF NOT EXISTS hotkeys (
                action    TEXT PRIMARY KEY NOT NULL,
                key       TEXT NOT NULL,
                modifiers TEXT NOT NULL DEFAULT ''
            );
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    private SqliteConnection Open()
        => SqliteConnectionPolicy.Open(_connectionString);

    // ---------------- Settings (generic string key/value) ----------------

    public string? GetString(string key, string? defaultValue = null)
    {
        if (!_isAvailable) return defaultValue;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM settings WHERE key = $k LIMIT 1;";
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar() as string ?? defaultValue;
        }
        catch (Exception ex) when (IsRecoverableStorageFailure(ex))
        {
            _log.LogWarning(ex, "GetString({Key}) failed — returning default", key);
            return defaultValue;
        }
    }

    public void SetString(string key, string value)
    {
        if (!_isAvailable) return;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO settings (key, value) VALUES ($k, $v)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) when (IsRecoverableStorageFailure(ex))
        {
            _log.LogWarning(ex, "SetString({Key}) failed", key);
        }
    }

    public bool GetBool(string key, bool defaultValue)
    {
        var raw = GetString(key);
        return bool.TryParse(raw, out var value) ? value : defaultValue;
    }

    public void SetBool(string key, bool value) => SetString(key, value ? "true" : "false");

    public int GetInt(string key, int defaultValue)
    {
        var raw = GetString(key);
        return int.TryParse(raw, out var v) ? v : defaultValue;
    }

    public void SetInt(string key, int value) => SetString(key, value.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public double GetDouble(string key, double defaultValue)
    {
        var raw = GetString(key);
        return double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : defaultValue;
    }

    public void SetDouble(string key, double value)
        => SetString(key, value.ToString(System.Globalization.CultureInfo.InvariantCulture));

    // ---------------- Hotkey overrides ----------------

    public HotkeyOverride? GetHotkey(string action)
    {
        if (string.IsNullOrWhiteSpace(action)) return null;
        if (!_isAvailable) return null;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT action, key, modifiers FROM hotkeys WHERE action = $a LIMIT 1;";
            cmd.Parameters.AddWithValue("$a", action);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return null;

            return new HotkeyOverride(reader.GetString(0), reader.GetString(1), reader.GetString(2));
        }
        catch (Exception ex) when (IsRecoverableStorageFailure(ex))
        {
            _log.LogWarning(ex, "GetHotkey({Action}) failed", action);
            return null;
        }
    }

    public IReadOnlyList<HotkeyOverride> GetHotkeys()
    {
        var result = new List<HotkeyOverride>();
        if (!_isAvailable) return result;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT action, key, modifiers FROM hotkeys ORDER BY action;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                result.Add(new HotkeyOverride(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }
        catch (Exception ex) when (IsRecoverableStorageFailure(ex))
        {
            _log.LogWarning(ex, "GetHotkeys failed");
        }

        return result;
    }

    public void SetHotkey(string action, string key, string modifiers)
    {
        if (string.IsNullOrWhiteSpace(action) || string.IsNullOrWhiteSpace(key)) return;
        if (!_isAvailable) return;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO hotkeys (action, key, modifiers) VALUES ($a, $k, $m)
                ON CONFLICT(action) DO UPDATE SET
                    key = excluded.key,
                    modifiers = excluded.modifiers;
                """;
            cmd.Parameters.AddWithValue("$a", action);
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$m", modifiers ?? string.Empty);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) when (IsRecoverableStorageFailure(ex))
        {
            _log.LogWarning(ex, "SetHotkey({Action}) failed", action);
        }
    }

    public void RemoveHotkey(string action)
    {
        if (string.IsNullOrWhiteSpace(action)) return;
        if (!_isAvailable) return;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM hotkeys WHERE action = $a;";
            cmd.Parameters.AddWithValue("$a", action);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) when (IsRecoverableStorageFailure(ex))
        {
            _log.LogWarning(ex, "RemoveHotkey({Action}) failed", action);
        }
    }

    /// <summary>
    /// V140-367: a copy of the whole store (settings, shortcuts, recent folders), for
    /// <see cref="RestoreSnapshot"/>. Null when settings aren't stored. The caller disposes it.
    /// </summary>
    internal SqliteConnection? TakeSnapshot()
    {
        if (!_isAvailable)
            return null;

        var copy = new SqliteConnection("Data Source=:memory:");
        copy.Open();
        using var conn = Open();
        conn.BackupDatabase(copy);
        return copy;
    }

    /// <summary>Puts the whole store back the way <see cref="TakeSnapshot"/> found it.</summary>
    internal void RestoreSnapshot(SqliteConnection snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!_isAvailable)
            return;

        using var conn = Open();
        snapshot.BackupDatabase(conn);
    }

    internal void ApplyPortableSettings(
        IReadOnlyDictionary<string, string> settings,
        IReadOnlyList<HotkeyOverride> hotkeys,
        Action<int>? afterMutationForTests = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(hotkeys);
        if (!_isAvailable)
            throw new InvalidOperationException(Strings.SettingsStorageUnavailable);

        using var conn = Open();
        using var transaction = conn.BeginTransaction();
        var mutations = 0;

        foreach (var item in settings.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            using var command = conn.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO settings (key, value) VALUES ($key, $value)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            command.Parameters.AddWithValue("$key", item.Key);
            command.Parameters.AddWithValue("$value", item.Value);
            command.ExecuteNonQuery();
            afterMutationForTests?.Invoke(++mutations);
        }

        foreach (var hotkey in hotkeys.OrderBy(item => item.Action, StringComparer.Ordinal))
        {
            using var command = conn.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO hotkeys (action, key, modifiers) VALUES ($action, $key, $modifiers)
                ON CONFLICT(action) DO UPDATE SET
                    key = excluded.key,
                    modifiers = excluded.modifiers;
                """;
            command.Parameters.AddWithValue("$action", hotkey.Action);
            command.Parameters.AddWithValue("$key", hotkey.Key);
            command.Parameters.AddWithValue("$modifiers", hotkey.Modifiers);
            command.ExecuteNonQuery();
            afterMutationForTests?.Invoke(++mutations);
        }

        transaction.Commit();
    }

    /// <summary>
    /// Puts back values captured before an import, in one transaction. A null value means the
    /// setting or shortcut wasn't there, so it is removed.
    /// </summary>
    internal void RestorePortableSettings(
        IReadOnlyDictionary<string, string?> settings,
        IReadOnlyDictionary<string, HotkeyOverride?> hotkeys)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(hotkeys);
        if (!_isAvailable)
            throw new InvalidOperationException(Strings.SettingsStorageUnavailable);

        using var conn = Open();
        using var transaction = conn.BeginTransaction();
        foreach (var item in settings)
        {
            using var command = conn.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = item.Value is null
                ? "DELETE FROM settings WHERE key = $key;"
                : "INSERT INTO settings (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
            command.Parameters.AddWithValue("$key", item.Key);
            if (item.Value is not null)
                command.Parameters.AddWithValue("$value", item.Value);
            command.ExecuteNonQuery();
        }

        foreach (var item in hotkeys)
        {
            using var command = conn.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = item.Value is null
                ? "DELETE FROM hotkeys WHERE action = $action;"
                : "INSERT INTO hotkeys (action, key, modifiers) VALUES ($action, $key, $modifiers) ON CONFLICT(action) DO UPDATE SET key = excluded.key, modifiers = excluded.modifiers;";
            command.Parameters.AddWithValue("$action", item.Key);
            if (item.Value is { } hotkey)
            {
                command.Parameters.AddWithValue("$key", hotkey.Key);
                command.Parameters.AddWithValue("$modifiers", hotkey.Modifiers);
            }
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    // ---------------- Recent folders MRU ----------------

    public void TouchRecentFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!_isAvailable) return;

        try
        {
            var normalizedPath = NormalizeRecentFolderPath(path);
            if (!Directory.Exists(normalizedPath)) return;

            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM recent_folders
                WHERE lower(path) = lower($p) AND path <> $p;

                INSERT INTO recent_folders (path, last_opened) VALUES ($p, $t)
                ON CONFLICT(path) DO UPDATE SET last_opened = excluded.last_opened;

                DELETE FROM recent_folders WHERE path NOT IN (
                    SELECT path FROM recent_folders ORDER BY last_opened DESC LIMIT 10
                );
                """;
            cmd.Parameters.AddWithValue("$p", normalizedPath);
            cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) when (IsRecoverableStorageFailure(ex))
        {
            _log.LogWarning(ex, "TouchRecentFolder failed");
        }
    }

    /// <summary>Drops a folder the user tried to open and that is gone for good.</summary>
    public void RemoveRecentFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!_isAvailable) return;

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM recent_folders WHERE lower(path) = lower($p);";
            cmd.Parameters.AddWithValue("$p", path);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) when (IsRecoverableStorageFailure(ex))
        {
            _log.LogWarning(ex, "RemoveRecentFolder failed");
        }
    }

    public IReadOnlyList<string> GetRecentFolders(int max = 10)
    {
        var result = new List<string>();
        if (!_isAvailable) return result;
        if (max <= 0) return result;
        max = Math.Min(max, 100);

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT path FROM recent_folders ORDER BY last_opened DESC LIMIT $n;";
            cmd.Parameters.AddWithValue("$n", max);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                // The stored list as it is. Asking the disk whether each folder is still there
                // can take seconds on a share that is asleep, so the caller does that off the UI
                // thread and marks the ones that don't answer.
                result.Add(reader.GetString(0));
            }
        }
        catch (Exception ex) when (IsRecoverableStorageFailure(ex))
        {
            _log.LogWarning(ex, "GetRecentFolders failed");
        }
        return result;
    }

    private static string NormalizeRecentFolderPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        return Path.TrimEndingDirectorySeparator(fullPath);
    }

    // ---------------- Recent transfer destinations MRU ----------------

    public void TouchRecentTransferFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!_isAvailable) return;

        try
        {
            var normalizedPath = NormalizeRecentFolderPath(path);
            if (!Directory.Exists(normalizedPath)) return;

            var fresh = new List<string> { normalizedPath };
            foreach (var existing in GetRecentTransferFolders(max: 100))
            {
                if (!string.Equals(existing, normalizedPath, StringComparison.OrdinalIgnoreCase))
                    fresh.Add(existing);
                if (fresh.Count >= 10)
                    break;
            }

            SetString(Keys.RecentTransferFolders, JsonSerializer.Serialize(fresh));
        }
        catch (Exception ex) when (IsRecoverableStorageFailure(ex) || ex is JsonException)
        {
            _log.LogWarning(ex, "TouchRecentTransferFolder failed");
        }
    }

    public IReadOnlyList<string> GetRecentTransferFolders(int max = 10)
        => GetRecentFolderListSetting(Keys.RecentTransferFolders, max);

    private IReadOnlyList<string> GetRecentFolderListSetting(string key, int max)
    {
        var result = new List<string>();
        if (!_isAvailable) return result;
        if (max <= 0) return result;
        max = Math.Min(max, 100);

        try
        {
            var raw = GetString(key);
            if (string.IsNullOrWhiteSpace(raw))
                return result;

            var parsed = JsonSerializer.Deserialize<List<string>>(raw);
            if (parsed is null)
                return result;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in parsed)
            {
                if (string.IsNullOrWhiteSpace(folder)) continue;

                var normalizedPath = NormalizeRecentFolderPath(folder);
                if (!seen.Add(normalizedPath)) continue;
                if (!Directory.Exists(normalizedPath)) continue;

                result.Add(normalizedPath);
                if (result.Count >= max)
                    break;
            }
        }
        catch (Exception ex) when (IsRecoverableStorageFailure(ex) || ex is JsonException)
        {
            _log.LogWarning(ex, "GetRecentFolderListSetting({Key}) failed", key);
        }

        return result;
    }

    private static bool IsRecoverableStorageFailure(Exception ex)
        => ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException;

    // SQLITE_CORRUPT (11) and SQLITE_NOTADB (26). Everything else, such as busy, locked, full or
    // can't-open, says nothing about the file's contents.
    private static bool IsDamaged(Exception ex)
        => ex is SqliteException { SqliteErrorCode: 11 or 26 };
}

public sealed record HotkeyOverride(string Action, string Key, string Modifiers);

/// <summary>
/// Strongly-typed setting keys so callers don't pass raw strings. Add keys here as new
/// settings surface — the compiler catches typos.
/// </summary>
public static class Keys
{
    public const string UpdateCheckEnabled = "update-check.enabled";

    // Window state
    public const string WindowLeft   = "window.left";
    public const string WindowTop    = "window.top";
    public const string WindowWidth  = "window.width";
    public const string WindowHeight = "window.height";
    public const string WindowMaximized = "window.maximized";

    // Viewer chrome
    public const string RememberWindowPlacement = "general.remember-window-placement";
    public const string FilmstripVisible = "viewer.filmstrip.visible";
    /// <summary>V140-385: a normal window shows no title bar; the picture moves it.</summary>
    public const string HideTitleBar = "viewer.hide-title-bar";
    public const string MetadataHudVisible = "viewer.metadata-hud.visible";
    public const string ZoomLock = "viewer.zoom-lock";
    public const string TransparencyGrid = "viewer.transparency-grid";
    public const string FocusPeaking = "viewer.focus-peaking";
    public const string ExposureClipping = "viewer.exposure-clipping";
    public const string LoupeFactor = "viewer.loupe-factor";
    public const string RestoreLastSession = "general.restore-last-session";
    public const string FollowExplorerSort = "viewer.follow-explorer-sort";
    public const string ReuseWindow = "general.reuse-window";
    public const string WheelNavigation = "viewer.wheel-navigation";
    /// <summary>Fit stops at 100%, so a picture smaller than the window isn't enlarged.</summary>
    public const string DontEnlargeSmallPictures = "viewer.dont-enlarge-small-pictures";
    public const string PhotoTextIndex = "catalog.photo-text-index";
    public const string LastImagePath = "session.last-image-path";
    public const string ColorManagement = "viewer.color-management";
    public const string HdrToneMapOperator = "viewer.hdr-tonemap-operator";
    public const string HdrOcioView = "viewer.hdr-ocio-view";
    public const string HdrOcioDisplay = "viewer.hdr-ocio-display";
    public const string SoftProofProfile = "viewer.soft-proof-profile";
    public const string SoftProofIntent = "viewer.soft-proof-intent";
    public const string SoftProofBlackPoint = "viewer.soft-proof-black-point";
    public const string SoftProofGamutWarning = "viewer.soft-proof-gamut-warning";
    public const string WatchFoldersEnabled = "batch.watch-folders-enabled";
    public const string WatchFolders = "batch.watch-folders";
    public const string StopAtEnds = "viewer.stop-at-ends";
    /// <summary>No longer read: deletes happen at once and offer Undo. Kept so old files still import.</summary>
    public const string ConfirmRecycleBinDelete = "viewer.delete.confirm-recycle";

    /// <summary>Whether a JPEG crop or turn that needs edge trimming goes the lossless way. Off: re-encode.</summary>
    public const string LosslessJpegTrimPreferred = "viewer.jpeg.lossless-trim-preferred";
    public const string AccessibilityReduceMotion = "accessibility.reduce-motion";
    public const string ExcludeFromCapture = "privacy.exclude-from-capture";
    public const string KeepModifiedDate = "viewer.writeback.keep-modified-date";
    /// <summary>V140-230: the programs behind Open with, as JSON. Machine-specific, so not exported.</summary>
    public const string OpenWithPrograms = "viewer.open-with.programs";
    // Legacy: read once and moved into ThemeMode by ThemeService.MigrateHighContrastPreference.
    public const string AccessibilityHighContrast = "accessibility.high-contrast";
    public const string RecentTransferFolders = "viewer.transfer.recent-folders";
    public const string ArchiveRightToLeft = "viewer.archive.right-to-left";
    public const string ArchiveOldScanFilter = "viewer.archive.old-scan-filter";
    public const string ArchiveSpreadMode = "viewer.archive.spread-mode";
    public const string ArchiveContinuousMode = "viewer.archive.continuous-mode";
    public const string WholeSlideImages = "viewer.whole-slide-lab-pack";
    public const string BioFormatsTools = "viewer.bioformats-tools";
    public const string BioFormatsJava = "viewer.bioformats-java";
    public const string FilterPluginFolder = "plugins.8bf-folder";
    public const string GmicPath = "plugins.gmic-path";
    public const string HuginFolder = "plugins.hugin-folder";
    public const string OiioSidecar = "viewer.oiio-sidecar";
    public const string WasmWebpSandbox = "viewer.wasm-webp-sandbox";
    public const string StreamTiffPyramids = "viewer.stream-tiff-pyramids";
    public const string Locale = "locale";
    public const string ViewerSortMode = "viewer.sort-mode";
    public const string SiblingFolderAutoSwitch = "viewer.sibling-folder-auto-switch";
    public const string PairRawAndJpeg = "viewer.pair-raw-jpeg";
    public const string GalleryTileSize = "gallery.tile-size";
    public const string GalleryShowMarks = "gallery.show-marks";
    public const string GalleryStackBursts = "gallery.stack-bursts";
    public const string GalleryStackCovers = "gallery.stack-covers";
    public const string WritebackBackupPolicy = "writeback.backup-policy";
    public const string WritebackConfirmFirst = "writeback.confirm-first";
    public const string WritebackBackupCapMb = "writeback.backup-cap-mb";
    public const string ThemeMode = "appearance.theme";
    public const string DuplicateKeepRules = "duplicates.keep-rules";
    public const string SemanticSearchMaxCandidates = "semantic-search.max-candidates";
    public const string SemanticSearchModel = "semantic-search.model";
    public const string EnabledPlugins = "plugins.enabled";
    public const string EnabledScripts = "scripts.enabled";
}
