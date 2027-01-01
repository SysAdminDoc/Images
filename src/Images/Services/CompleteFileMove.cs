using System.IO;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// Between two drives a move is a copy and then a delete, and Windows reports success even when that
/// delete fails. This either moves the file or leaves it where it was and throws.
/// </summary>
internal static class CompleteFileMove
{
    public static void Move(string source, string destination)
    {
        File.Move(source, destination);
        if (string.Equals(Path.GetPathRoot(Path.GetFullPath(source)), Path.GetPathRoot(Path.GetFullPath(destination)), StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(source))
        {
            return;
        }

        var attributes = File.GetAttributes(source);
        try
        {
            File.SetAttributes(source, attributes & ~FileAttributes.ReadOnly);
            File.Delete(source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryRestore(source, attributes);
            File.SetAttributes(destination, FileAttributes.Normal);
            File.Delete(destination);
            throw new IOException(Strings.Format(nameof(Strings.CompleteFileMoveRemoveFailedFormat), Path.GetFileName(source), ex.Message), ex);
        }
    }

    private static void TryRestore(string path, FileAttributes attributes)
    {
        try { File.SetAttributes(path, attributes); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
