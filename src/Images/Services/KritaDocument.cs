using System.IO;
using System.IO.Compression;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// V140-365: a Krita .kra is a ZIP whose <c>mergedimage.png</c> holds the picture as the canvas
/// shows it, the same layout as OpenRaster. Images opens that picture, read under the archive
/// book's limits, and nothing else in the file.
/// </summary>
internal static class KritaDocument
{
    private const string MergedImage = "mergedimage.png";

    internal static bool IsKrita(string extension)
        => extension.TrimStart('.').Equals("kra", StringComparison.OrdinalIgnoreCase);

    /// <summary>The flattened picture inside <paramref name="stream"/>, as PNG bytes.</summary>
    /// <exception cref="InvalidDataException">
    /// The file isn't a ZIP, lists too many entries, has a picture larger than an archive page may
    /// be, or was saved without the flattened picture.
    /// </exception>
    internal static MemoryStream OpenMergedImage(Stream stream)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > ArchiveBudgetPolicy.MaxEntryCount)
            throw new InvalidDataException(Strings.Format(nameof(Strings.KritaTooManyEntriesFormat), zip.Entries.Count, ArchiveBudgetPolicy.MaxEntryCount));

        var entry = zip.GetEntry(MergedImage)
            ?? throw new InvalidDataException(Strings.KritaSavedWithoutPreview);
        if (entry.Length > ArchiveBookService.MaxArchivePageBytes)
            throw new InvalidDataException(Strings.Format(nameof(Strings.ArchivePageTooLargeFormat), MergedImage));

        // The declared size isn't trusted: the copy stops one byte past the limit.
        var merged = new MemoryStream(capacity: (int)Math.Min(entry.Length, 1L << 20));
        using (var source = entry.Open())
        {
            var buffer = new byte[81920];
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (merged.Length + read > ArchiveBookService.MaxArchivePageBytes)
                    throw new InvalidDataException(Strings.Format(nameof(Strings.ArchivePageTooLargeFormat), MergedImage));
                merged.Write(buffer, 0, read);
            }
        }

        merged.Position = 0;
        return merged;
    }
}
