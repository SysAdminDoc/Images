using System.IO;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// Puts a finished temporary file in the place of an existing one. File.Replace keeps the existing
/// file's creation date, attributes, permissions and alternate data streams (the Mark of the Web is
/// one); a move over it would drop them all. File.Replace works within one volume, so a temporary
/// file on another volume is first copied beside the target.
/// </summary>
internal static class AtomicFileReplace
{
    private const int NotSameDevice = unchecked((int)0x80070011);
    private const int UnableToMoveReplacement = unchecked((int)0x80070498);

    public static void Replace(string sourcePath, string targetPath)
        => Replace(sourcePath, targetPath, static (source, target, backup) => File.Replace(source, target, backup, ignoreMetadataErrors: true));

    /// <summary>
    /// For an edit in place: the file must still be there. A photo moved or deleted while the edit
    /// ran stays that way, where <see cref="Replace(string, string)"/> would write it back under its
    /// old name (the copy that moved keeping whatever the edit took out).
    /// </summary>
    /// <exception cref="FileNotFoundException"><paramref name="targetPath"/> is gone.</exception>
    public static void ReplaceExisting(string sourcePath, string targetPath)
    {
        if (!File.Exists(targetPath))
            throw new FileNotFoundException(Strings.Format(nameof(Strings.MetadataWriteMissingFormat), Path.GetFileName(targetPath)), targetPath);

        // File.Replace itself fails once the file is gone, so it can't vanish between here and there.
        Replace(sourcePath, targetPath);
    }

    /// <param name="replaceFile">File.Replace with a backup name, or a test's stand-in for it.</param>
    internal static void Replace(string sourcePath, string targetPath, Action<string, string, string> replaceFile)
    {
        if (!File.Exists(targetPath))
        {
            File.Move(sourcePath, targetPath, overwrite: true);
            return;
        }

        var folder = Path.GetDirectoryName(Path.GetFullPath(targetPath)) ?? throw new IOException(Strings.FileNoFolder);
        if (SameDrive(sourcePath, targetPath))
        {
            try
            {
                ReplaceKeepingBackup(sourcePath, targetPath, folder, replaceFile);
                return;
            }
            catch (IOException ex) when (ex.HResult is NotSameDevice or UnableToMoveReplacement)
            {
                // A folder mounted from another volume shares the drive letter. With a backup name
                // ReplaceFileW leaves both files under their own names on these errors.
            }
        }

        var staged = Path.Combine(folder, $".images-replace-{Guid.NewGuid():N}{Path.GetExtension(targetPath)}.tmp");
        File.Copy(sourcePath, staged);
        try
        {
            ReplaceKeepingBackup(staged, targetPath, folder, replaceFile);
        }
        finally
        {
            if (File.Exists(staged))
                File.Delete(staged);
        }

        File.Delete(sourcePath);
    }

    /// <summary>
    /// Replaces through a backup beside the target. Without a backup name, ReplaceFileW error 1176
    /// means the original is already deleted; with one, 1176 leaves both files under their own names
    /// and 1177 leaves the original under the backup name, so it can always be put back.
    /// </summary>
    private static void ReplaceKeepingBackup(string sourcePath, string targetPath, string folder, Action<string, string, string> replaceFile)
    {
        var backupPath = Path.Combine(folder, $".images-replace-{Guid.NewGuid():N}{Path.GetExtension(targetPath)}.bak");
        try
        {
            replaceFile(sourcePath, targetPath, backupPath);
        }
        catch
        {
            RestoreMissingTarget(backupPath, targetPath);
            throw;
        }

        try
        {
            File.Delete(backupPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The new file is in place; a leftover backup only takes space.
        }
    }

    /// <summary>
    /// Moves a backup back to the target's name when a failed replace left that name empty. If the
    /// move fails too, the backup stays on disk rather than being lost.
    /// </summary>
    internal static void RestoreMissingTarget(string backupPath, string targetPath)
    {
        if (File.Exists(targetPath) || !File.Exists(backupPath))
            return;

        try
        {
            File.Move(backupPath, targetPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leave the backup where it is for the caller's error and the leftover tidy.
        }
    }

    private static bool SameDrive(string first, string second)
        => string.Equals(
            Path.GetPathRoot(Path.GetFullPath(first)),
            Path.GetPathRoot(Path.GetFullPath(second)),
            StringComparison.OrdinalIgnoreCase);
}
