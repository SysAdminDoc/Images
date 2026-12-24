using System.Globalization;
using System.IO;
using ImageMagick;

namespace Images.Services;

/// <summary>What a rename pattern can say about one photo.</summary>
/// <param name="Name">The name <c>{name}</c> stands for, usually the file's own name.</param>
/// <param name="SourceName">The file's own name, for <c>{sourceName}</c>.</param>
/// <param name="Captured">When the camera took it, from EXIF, in the camera's own time.</param>
public sealed record RenameFacts(
    string Name,
    string SourceName,
    string Extension,
    DateTime? Captured,
    DateTime Modified,
    string? CameraMake,
    string? CameraModel)
{
    /// <summary>The time <c>{date}</c> and <c>{time}</c> use: the capture time, else the modified time.</summary>
    public DateTime When => Captured ?? Modified;
}

/// <param name="Start">The number the first photo gets.</param>
/// <param name="Padding">How many digits the number has at least.</param>
public sealed record RenameCounter(int Start = 1, int Padding = 3);

/// <summary>
/// The one implementation of rename tokens, shared by the rename window, macros and the batch
/// processor. Dates come from the capture time when the photo has one.
/// </summary>
public static class RenamePattern
{
    /// <summary>The tokens offered as buttons, in the order shown.</summary>
    public static IReadOnlyList<string> Tokens { get; } =
        ["{name}", "{date}", "{time}", "{year}", "{month}", "{day}", "{camera}", "{make}", "{counter}", "{ext}"];

    /// <summary>Reads the name, dates and camera of <paramref name="path"/>. EXIF that can't be read leaves those empty.</summary>
    public static RenameFacts ReadFacts(string path)
    {
        var info = new FileInfo(path);
        var name = Path.GetFileNameWithoutExtension(path);
        DateTime? captured = null;
        string? make = null;
        string? model = null;
        try
        {
            using var image = MagickSafeReader.Ping(path);
            if (image.GetExifProfile() is { } exif)
            {
                captured = ParseExifDate(exif.GetValue(ExifTag.DateTimeOriginal)?.Value)
                           ?? ParseExifDate(exif.GetValue(ExifTag.DateTimeDigitized)?.Value);
                make = Clean(exif.GetValue(ExifTag.Make)?.Value);
                model = Clean(exif.GetValue(ExifTag.Model)?.Value);
            }
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            // A file Magick can't read still gets a name from its modified time.
        }

        return new RenameFacts(
            name,
            name,
            Path.GetExtension(path),
            captured,
            info.Exists ? info.LastWriteTime : DateTime.Now,
            make,
            model);
    }

    /// <summary>Fills in <paramref name="pattern"/> for the photo at <paramref name="index"/> in the run.</summary>
    public static string Apply(string pattern, RenameFacts facts, int index, RenameCounter? counter = null)
    {
        counter ??= new RenameCounter();
        var when = facts.When;
        var number = (counter.Start + index).ToString(CultureInfo.InvariantCulture)
            .PadLeft(Math.Clamp(counter.Padding, 1, 9), '0');
        return pattern
            .Replace("{name}", facts.Name, StringComparison.OrdinalIgnoreCase)
            .Replace("{sourceName}", facts.SourceName, StringComparison.OrdinalIgnoreCase)
            .Replace("{counter}", number, StringComparison.OrdinalIgnoreCase)
            .Replace("{index}", number, StringComparison.OrdinalIgnoreCase)
            .Replace("{date}", when.ToString("yyyyMMdd", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{time}", when.ToString("HHmmss", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{year}", when.ToString("yyyy", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{month}", when.ToString("MM", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{day}", when.ToString("dd", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{camera}", CameraName(facts), StringComparison.OrdinalIgnoreCase)
            .Replace("{make}", facts.CameraMake ?? "", StringComparison.OrdinalIgnoreCase)
            .Replace("{ext}", facts.Extension.TrimStart('.'), StringComparison.OrdinalIgnoreCase);
    }

    // "Canon EOS 550D" rather than "Canon Canon EOS 550D": many cameras repeat the make in the model.
    private static string CameraName(RenameFacts facts)
    {
        var model = facts.CameraModel ?? "";
        var make = facts.CameraMake?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return make.Length > 0 && !model.StartsWith(make, StringComparison.OrdinalIgnoreCase)
            ? $"{make} {model}".Trim()
            : model;
    }

    private static DateTime? ParseExifDate(string? value)
        => DateTime.TryParseExact(value?.Trim(), "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : null;

    private static string? Clean(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim().TrimEnd('\0');
}
