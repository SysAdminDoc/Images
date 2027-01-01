using System.Globalization;
using System.IO;
using System.Security;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// V140-350: what a save cut short by a crash leaves behind. Beside the photo: a write's temporary
/// file (".images-….tmp", a sidecar's "….images-tmp") and a replace's backup of the original
/// (".images-replace-….bak"). Under %TEMP%\Images: an editor's work folder, which holds full copies
/// of the photo, location included. Anything younger than an hour may belong to a save that is still
/// running, so it stays.
/// </summary>
internal static class LeftoverTidyService
{
    private static readonly ILogger _log = Log.Get(nameof(LeftoverTidyService));

    private const string TempPrefix = ".images-";
    private const string ReplaceBackupPrefix = ".images-replace-";

    // A rotate, crop, repack or export uses its folder for seconds. A G'MIC or 8BF filter keeps one
    // for as long as its dialog is open, so those wait a day. The rest of %TEMP%\Images holds caches
    // that prune themselves.
    private static readonly (string Prefix, TimeSpan Age, bool OpenWithItsDialog)[] WorkFolders =
    [
        ("jpegtran-", JpegTranTransformService.LeftoverAge, false),
        ("repack-", JpegTranTransformService.LeftoverAge, false),
        ("encode-", JpegTranTransformService.LeftoverAge, false),
        ("gmic-", TimeSpan.FromDays(1), true),
        ("filter-", TimeSpan.FromDays(1), true),
    ];

    // A privacy reset doesn't wait the hour: a folder untouched for a minute isn't being written.
    internal static readonly TimeSpan PrivacyResetAge = TimeSpan.FromMinutes(1);

    internal static string TempRoot => Path.Combine(Path.GetTempPath(), "Images");

    /// <summary>
    /// Tidies a folder that was just opened: a rotate or crop's leftovers first, then every other
    /// writer's. Temporary files are deleted. A replace's backup may be the only copy of a photo but
    /// doesn't say which, so the Recovery Center offers it instead. Returns how many files went.
    /// </summary>
    internal static int CleanFolder(string folder, RecoveryCenterService recoveryCenter, DateTimeOffset now)
    {
        var tidied = JpegTranTransformService.CleanLeftovers(folder, recoveryCenter, now);
        string[] leftovers;
        try
        {
            leftovers = [.. Directory.GetFiles(folder, TempPrefix + "*"), .. Directory.GetFiles(folder, "*.images-tmp")];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return tidied;
        }

        foreach (var path in leftovers)
        {
            var name = Path.GetFileName(path);
            var backup = name.StartsWith(ReplaceBackupPrefix, StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase);
            var temporary = name.EndsWith(".images-tmp", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith(JpegTranTransformService.LeftoverPrefix, StringComparison.OrdinalIgnoreCase);
            try
            {
                if (!backup && !temporary || now - LastTouched(path) < JpegTranTransformService.LeftoverAge)
                    continue;

                if (backup)
                {
                    recoveryCenter.RecordLeftoverBackup(
                        path,
                        Path.Combine(folder, SuggestedName(path)),
                        Strings.LeftoverTidyBackupTitle,
                        Strings.Format(nameof(Strings.LeftoverTidyBackupDetailFormat), name));
                    continue;
                }

                File.Delete(path);
                recoveryCenter.RecordWriteback(
                    path,
                    Strings.LeftoverTidyTitle,
                    Strings.Format(nameof(Strings.LeftoverTidyRemovedFormat), name));
                tidied++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                _log.LogWarning(ex, "Could not tidy the leftover {Path}", path);
            }
        }

        return tidied;
    }

    /// <summary>
    /// Deletes the editors' work folders under <paramref name="root"/> once they're old enough. A
    /// <paramref name="privacyReset"/> takes a rotate, crop, repack or export's folder after a minute
    /// and leaves a filter's to its day, since its dialog may still be open. Returns how many went.
    /// </summary>
    internal static int CleanWorkFolders(string root, DateTimeOffset now, bool privacyReset = false)
    {
        string[] folders;
        try
        {
            folders = Directory.GetDirectories(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return 0;
        }

        var removed = 0;
        foreach (var folder in folders)
        {
            var name = Path.GetFileName(folder);
            var work = WorkFolders.FirstOrDefault(entry => name.StartsWith(entry.Prefix, StringComparison.OrdinalIgnoreCase));
            var age = privacyReset && work.Age != default && !work.OpenWithItsDialog ? PrivacyResetAge : work.Age;
            try
            {
                var info = new DirectoryInfo(folder);
                if (age == default || (info.Attributes & FileAttributes.ReparsePoint) != 0 || now - LastTouched(info) < age)
                    continue;

                info.Delete(recursive: true);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                _log.LogWarning(ex, "Could not delete the work folder {Folder}", folder);
            }
        }

        return removed;
    }

    // The later of its dates: a file being written now is touched now, whatever it was copied from.
    private static DateTimeOffset LastTouched(string path)
        => LastTouched(new FileInfo(path));

    private static DateTimeOffset LastTouched(FileSystemInfo entry)
    {
        var created = entry.CreationTimeUtc;
        var written = entry.LastWriteTimeUtc;
        return new DateTimeOffset(created > written ? created : written, TimeSpan.Zero);
    }

    // ".images-replace-<id>.jpg.bak" puts back as "Recovered photo 2026-12-31 18.40.jpg".
    private static string SuggestedName(string backupPath)
        => Strings.Format(
            nameof(Strings.RecoveryCenterLeftoverBackupNameFormat),
            LastTouched(backupPath).ToLocalTime().ToString("yyyy-MM-dd HH.mm", CultureInfo.InvariantCulture)) +
            Path.GetExtension(Path.GetFileNameWithoutExtension(backupPath));
}
