using System.IO;
using System.Security;
using System.Xml;
using System.Xml.Linq;

namespace Images.Services;

public static class SidecarCompanionFiles
{
    public static IReadOnlyList<RecoverySidecarMove> TryMoveAlongside(string oldImagePath, string newImagePath)
    {
        var moved = new List<RecoverySidecarMove>();
        foreach (var plan in EnumerateMovePlans(oldImagePath, newImagePath))
        {
            try
            {
                if (!File.Exists(plan.SourcePath))
                    continue;

                if (SamePathOrdinal(plan.SourcePath, plan.DestinationPath))
                    continue;

                if (DestinationExistsForDifferentPath(plan.SourcePath, plan.DestinationPath))
                    continue;

                var folder = Path.GetDirectoryName(plan.DestinationPath);
                if (string.IsNullOrWhiteSpace(folder))
                    continue;

                Directory.CreateDirectory(folder);
                File.Move(plan.SourcePath, plan.DestinationPath, overwrite: false);
                moved.Add(new RecoverySidecarMove(plan.SourcePath, plan.DestinationPath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
            {
                // Sidecars are metadata companions. Primary file operations have
                // already succeeded, so sidecar carry is strictly best-effort.
            }
        }

        return moved;
    }

    public static bool WouldOverwriteDestination(string oldImagePath, string newImagePath)
    {
        foreach (var plan in EnumerateMovePlans(oldImagePath, newImagePath))
        {
            try
            {
                if (File.Exists(plan.SourcePath) &&
                    DestinationExistsForDifferentPath(plan.SourcePath, plan.DestinationPath))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
            {
                continue;
            }
        }

        return false;
    }

    internal static IReadOnlyList<SidecarMovePlan> EnumerateMovePlans(string oldImagePath, string newImagePath)
    {
        var plans = new List<SidecarMovePlan>();
        var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Add(oldImagePath + ".xmp", newImagePath + ".xmp");

        var oldFolder = Path.GetDirectoryName(oldImagePath);
        var oldStem = Path.GetFileNameWithoutExtension(oldImagePath);
        var newFolder = Path.GetDirectoryName(newImagePath);
        var newStem = Path.GetFileNameWithoutExtension(newImagePath);
        if (!string.IsNullOrWhiteSpace(oldFolder) &&
            !string.IsNullOrWhiteSpace(oldStem) &&
            !string.IsNullOrWhiteSpace(newFolder) &&
            !string.IsNullOrWhiteSpace(newStem) &&
            !BelongsToAnotherImage(oldImagePath, oldFolder, oldStem))
        {
            Add(
                Path.Combine(oldFolder, oldStem + ".xmp"),
                Path.Combine(newFolder, newStem + ".xmp"));
        }

        return plans;

        void Add(string sourcePath, string destinationPath)
        {
            var normalizedSource = NormalizePath(sourcePath);
            if (!seenSources.Add(normalizedSource))
                return;

            plans.Add(new SidecarMovePlan(normalizedSource, NormalizePath(destinationPath)));
        }
    }

    /// <summary>The "DSC1.xmp" next to a picture called DSC1, or null when there's none or it isn't this picture's.</summary>
    internal static string? FindStemSidecar(string imagePath)
    {
        var folder = Path.GetDirectoryName(imagePath);
        var stem = Path.GetFileNameWithoutExtension(imagePath);
        if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(stem))
            return null;

        var sidecarPath = Path.Combine(folder, stem + ".xmp");
        return File.Exists(sidecarPath) && !BelongsToAnotherImage(imagePath, folder, stem) ? sidecarPath : null;
    }

    /// <summary>
    /// The sidecar that holds a picture's own metadata: <c>photo.jpg.xmp</c>, then <c>photo.xmp</c>
    /// when it is this picture's, and otherwise a new <c>photo.jpg.xmp</c>. Every write goes through
    /// here, so a JPEG shot along with a RAW file never changes the RAW's sidecar.
    /// </summary>
    public static string SidecarPathFor(string imagePath)
    {
        var full = imagePath + ".xmp";
        return File.Exists(full) ? full : FindStemSidecar(imagePath) ?? full;
    }

    /// <summary>
    /// Whether a sidecar holds this picture's metadata, or would once written: its "name.ext.xmp",
    /// or the "stem.xmp" when there's no "name.ext.xmp" and the stem sidecar isn't another
    /// picture's. A gallery tile uses it to tell whether a changed sidecar moved its marks (V140-313).
    /// </summary>
    internal static bool IsSidecarOf(string sidecarPath, string imagePath)
    {
        if (SamePathIgnoreCase(sidecarPath, imagePath + ".xmp"))
            return true;

        var folder = Path.GetDirectoryName(imagePath);
        var stem = Path.GetFileNameWithoutExtension(imagePath);
        return !string.IsNullOrWhiteSpace(folder) &&
            !string.IsNullOrWhiteSpace(stem) &&
            SamePathIgnoreCase(sidecarPath, Path.Combine(folder, stem + ".xmp")) &&
            !File.Exists(imagePath + ".xmp") &&
            !BelongsToAnotherImage(imagePath, folder, stem);
    }

    /// <summary>
    /// The sidecars of a RAW+JPEG pair taken as a whole: each file's "name.ext.xmp", and the
    /// "stem.xmp" when it belongs to either of them rather than to a third picture.
    /// </summary>
    internal static IReadOnlyList<string> FindPairSidecars(string imagePath, string pairedPath)
    {
        var found = new List<string>();
        foreach (var candidate in new[] { imagePath + ".xmp", pairedPath + ".xmp", FindStemSidecar(imagePath) ?? FindStemSidecar(pairedPath) })
        {
            if (candidate is not null && File.Exists(candidate) && !found.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                found.Add(candidate);
        }

        return found;
    }

    /// <summary>
    /// A sidecar named like "DSC1.xmp" can stand for any picture called DSC1. Adobe programs write
    /// down which one. Without that, it holds the edits of the RAW file next to it, so a JPEG shot
    /// along with it must not take it away.
    /// </summary>
    private static bool BelongsToAnotherImage(string imagePath, string folder, string stem)
    {
        try
        {
            var sidecarPath = Path.Combine(folder, stem + ".xmp");
            if (!File.Exists(sidecarPath))
                return false;

            var others = Directory.EnumerateFiles(folder, stem + ".*").Where(other =>
                !SamePathIgnoreCase(other, imagePath) &&
                string.Equals(Path.GetFileNameWithoutExtension(other), stem, StringComparison.OrdinalIgnoreCase) &&
                SupportedImageFormats.IsSupported(other)).ToList();
            if (others.Count == 0)
                return false;

            var extension = Path.GetExtension(imagePath);
            if (ReadPictureExtension(sidecarPath) is { } named)
                return !extension.TrimStart('.').Equals(named, StringComparison.OrdinalIgnoreCase);

            return !SupportedImageFormats.IsRawExtension(extension) ||
                others.Any(other => SupportedImageFormats.IsRawExtension(Path.GetExtension(other)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    private static string? ReadPictureExtension(string sidecarPath)
    {
        try
        {
            XName name = XName.Get("SidecarForExtension", "http://ns.adobe.com/photoshop/1.0/");
            var document = BoundedXmlReader.Load(sidecarPath);
            var value = document.Descendants().Attributes(name).FirstOrDefault()?.Value
                ?? document.Descendants(name).FirstOrDefault()?.Value;
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim().TrimStart('.');
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException)
        {
            return null;
        }
    }

    private static bool DestinationExistsForDifferentPath(string sourcePath, string destinationPath)
    {
        if (!File.Exists(destinationPath) && !Directory.Exists(destinationPath))
            return false;

        return !SamePathIgnoreCase(sourcePath, destinationPath);
    }

    private static bool SamePathIgnoreCase(string left, string right)
        => string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.OrdinalIgnoreCase);

    private static bool SamePathOrdinal(string left, string right)
        => string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.Ordinal);

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            return path;
        }
    }

    internal sealed record SidecarMovePlan(string SourcePath, string DestinationPath);
}
