using System.IO;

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
    {
        if (!File.Exists(targetPath))
        {
            File.Move(sourcePath, targetPath, overwrite: true);
            return;
        }

        if (SameDrive(sourcePath, targetPath))
        {
            try
            {
                File.Replace(sourcePath, targetPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                return;
            }
            catch (IOException ex) when (ex.HResult is NotSameDevice or UnableToMoveReplacement)
            {
                // A folder mounted from another volume shares the drive letter; the target is untouched.
            }
        }

        var folder = Path.GetDirectoryName(Path.GetFullPath(targetPath)) ?? throw new IOException("The file has no folder.");
        var staged = Path.Combine(folder, $".images-replace-{Guid.NewGuid():N}{Path.GetExtension(targetPath)}.tmp");
        File.Copy(sourcePath, staged);
        try
        {
            File.Replace(staged, targetPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
        }
        finally
        {
            if (File.Exists(staged))
                File.Delete(staged);
        }

        File.Delete(sourcePath);
    }

    private static bool SameDrive(string first, string second)
        => string.Equals(
            Path.GetPathRoot(Path.GetFullPath(first)),
            Path.GetPathRoot(Path.GetFullPath(second)),
            StringComparison.OrdinalIgnoreCase);
}
