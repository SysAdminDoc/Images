using System.IO;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public enum WritebackBackupMode
{
    None,
    SameFolder,
    AppLocal,
}

public static class WritebackGuardService
{
    private static readonly ILogger _log = Log.Get("Images.WritebackGuard");

    public const int DefaultBackupCapMegabytes = 2048;

    /// <summary>Off only when someone turned it off. Anything else keeps a copy.</summary>
    public static WritebackBackupMode GetBackupMode(SettingsService settings)
    {
        var raw = settings.GetString(Keys.WritebackBackupPolicy, "app-local");
        return raw switch
        {
            "none" => WritebackBackupMode.None,
            "same-folder" => WritebackBackupMode.SameFolder,
            _ => WritebackBackupMode.AppLocal,
        };
    }

    public static long GetBackupCapBytes(SettingsService settings)
        => Math.Max(1, settings.GetInt(Keys.WritebackBackupCapMb, DefaultBackupCapMegabytes)) * 1024L * 1024;

    /// <summary>
    /// Keeps a copy the way the settings say, then deletes the oldest app-data copies until they fit
    /// the size cap. Throws when a copy was wanted but couldn't be made.
    /// </summary>
    public static string? EnsureBackup(string sourcePath, SettingsService settings)
    {
        var mode = GetBackupMode(settings);
        var backupPath = EnsureBackup(sourcePath, mode);
        if (mode == WritebackBackupMode.AppLocal && Path.GetDirectoryName(backupPath) is { } folder)
            TrimBackups(folder, GetBackupCapBytes(settings), backupPath!);
        return backupPath;
    }

    internal static void TrimBackups(string folder, long capBytes, string keepPath)
    {
        try
        {
            var files = new DirectoryInfo(folder).EnumerateFiles()
                .OrderBy(file => file.CreationTimeUtc)
                .ThenBy(file => file.Name, StringComparer.Ordinal)
                .ToList();
            var total = files.Sum(file => file.Length);
            foreach (var file in files)
            {
                if (total <= capBytes)
                    break;
                if (string.Equals(file.FullName, keepPath, StringComparison.OrdinalIgnoreCase))
                    continue;

                var length = file.Length;
                file.Delete();
                total -= length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _log.LogWarning(ex, "writeback-guard: could not trim the copies in {Folder}", folder);
        }
    }

    public static bool ShouldConfirmFirst(SettingsService settings)
        => settings.GetBool(Keys.WritebackConfirmFirst, true);

    public static string? CreateBackup(string sourcePath, WritebackBackupMode mode)
    {
        if (mode == WritebackBackupMode.None || !File.Exists(sourcePath))
            return null;

        try
        {
            var backupPath = mode switch
            {
                WritebackBackupMode.SameFolder => BuildSameFolderBackupPath(sourcePath),
                WritebackBackupMode.AppLocal => BuildAppLocalBackupPath(sourcePath),
                _ => null,
            };

            if (backupPath is null) return null;

            var dir = Path.GetDirectoryName(backupPath);
            if (dir is not null) Directory.CreateDirectory(dir);

            File.Copy(sourcePath, backupPath, overwrite: false);
            // The photo's own sidecar too: an edit moves the face regions saved in it.
            if (File.Exists(sourcePath + ".xmp"))
                File.Copy(sourcePath + ".xmp", backupPath + ".xmp", overwrite: true);
            _log.LogInformation("writeback-guard: backed up {Source} to {Backup}", sourcePath, backupPath);
            return backupPath;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "writeback-guard: backup failed for {Source}", sourcePath);
            return null;
        }
    }

    /// <summary>
    /// Creates a backup and throws when the user has configured a backup policy
    /// but the copy could not be made. Destructive in-place writes must abort in
    /// that case instead of silently proceeding without the safety net the user
    /// opted into. Returns null (no throw) when the policy is None.
    /// </summary>
    public static string? EnsureBackup(string sourcePath, WritebackBackupMode mode)
    {
        if (mode == WritebackBackupMode.None)
            return null;

        var backupPath = CreateBackup(sourcePath, mode);
        if (backupPath is null && File.Exists(sourcePath))
            throw new IOException("A backup could not be created before overwriting the file. The write was canceled to protect your original.");

        return backupPath;
    }

    private static string BuildSameFolderBackupPath(string sourcePath)
    {
        var dir = Path.GetDirectoryName(sourcePath) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(sourcePath);
        var timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        return UniquePath(dir, $"{stem}_backup_{timestamp}", Path.GetExtension(sourcePath));
    }

    private static string? BuildAppLocalBackupPath(string sourcePath)
    {
        var backupRoot = AppStorage.TryGetAppDirectory("writeback-backups");
        if (backupRoot is null) return null;

        var timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        return UniquePath(backupRoot, $"{Path.GetFileNameWithoutExtension(sourcePath)}_{timestamp}", Path.GetExtension(sourcePath));
    }

    /// <summary>Two changes in the same second, or two photos with one name, each get their own copy.</summary>
    private static string UniquePath(string folder, string stem, string extension)
    {
        var path = Path.Combine(folder, stem + extension);
        for (var number = 2; File.Exists(path); number++)
            path = Path.Combine(folder, $"{stem} ({number}){extension}");
        return path;
    }
}
