using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using ImageMagick;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public enum CaptureTimeShiftStatus
{
    Shifted,
    NoCaptureDate,
    OutOfRange
}

/// <summary>
/// One photo in a capture time shift. <paramref name="Before"/> and <paramref name="After"/> are in
/// the form XMP stores dates (2026-07-04T09:30:00, with the offset when it is known).
/// </summary>
public sealed record CaptureTimeShiftRow(string Path, string? Before, string? After, CaptureTimeShiftStatus Status);

/// <summary>
/// V140-189: moves the capture time of many photos by the same amount, to fix a camera clock that
/// was off or to line up two cameras. The plan lists every photo before anything is written.
/// </summary>
public static class CaptureTimeShift
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(CaptureTimeShift));

    /// <summary>No photo is older than the first one, taken in 1826.</summary>
    public static readonly DateTime Earliest = new(1826, 1, 1);

    /// <summary>A hundred years either way is the most a shift can be.</summary>
    public const int MaxDays = 36_500;

    // "+1:00", "-0:30", "2" (hours), "-3d", "+1d 2:30", "1d2:30:15".
    private static readonly Regex Pattern = new(
        @"^(?<sign>[+-])?\s*(?:(?<d>\d{1,5})\s*d)?\s*(?:(?<h>\d{1,6})(?::(?<m>[0-5]\d)(?::(?<s>[0-5]\d))?)?)?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture);

    /// <summary>
    /// Reads a shift like "+1:00", "-0:30", "2" (hours) or "-2d 3:00" (days, then hours and
    /// minutes). Empty or zero isn't a shift.
    /// </summary>
    public static bool TryParse(string? text, out TimeSpan shift)
    {
        shift = TimeSpan.Zero;
        var match = Pattern.Match((text ?? "").Trim());
        if (!match.Success || (!match.Groups["d"].Success && !match.Groups["h"].Success))
            return false;

        long Number(string group) => match.Groups[group].Success ? long.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) : 0;
        var seconds = ((Number("d") * 24 + Number("h")) * 60 + Number("m")) * 60 + Number("s");
        if (seconds == 0 || seconds > MaxDays * 86_400L)
            return false;

        shift = TimeSpan.FromSeconds(match.Groups["sign"].Value == "-" ? -seconds : seconds);
        return true;
    }

    /// <summary>Adds the shift unless the result falls off the calendar.</summary>
    internal static bool TryAdd(DateTime local, TimeSpan shift, out DateTime moved)
    {
        moved = local;
        var ticks = local.Ticks + shift.Ticks;
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
            return false;

        moved = new DateTime(ticks, local.Kind);
        return true;
    }

    /// <summary>
    /// What the shift does to each photo. A photo with no capture date is skipped, and so is one
    /// whose new date would be before 1826 or in the future.
    /// </summary>
    public static IReadOnlyList<CaptureTimeShiftRow> Plan(
        IEnumerable<string> paths,
        TimeSpan shift,
        Func<string, string?> readCaptureDate,
        DateTime? today = null,
        CancellationToken cancellationToken = default)
    {
        var latest = (today ?? DateTime.Today).AddDays(2);
        var rows = new List<CaptureTimeShiftRow>();
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var before = readCaptureDate(path);
            if (!CaptureDateText.TryParse(before, out var date))
            {
                rows.Add(new CaptureTimeShiftRow(path, null, null, CaptureTimeShiftStatus.NoCaptureDate));
                continue;
            }

            before = date.ToXmp();
            rows.Add(TryAdd(date.Local, shift, out var moved) && moved >= Earliest && moved < latest
                ? new CaptureTimeShiftRow(path, before, (date with { Local = moved }).ToXmp(), CaptureTimeShiftStatus.Shifted)
                : new CaptureTimeShiftRow(path, before, null, CaptureTimeShiftStatus.OutOfRange));
        }

        return rows;
    }

    /// <summary>
    /// The capture date a shift starts from: the one Images and other programs read first (the
    /// JPEG's own, or a RAW file's sidecar), else the camera's EXIF by the one capture-date rule,
    /// which falls back to the digitized date.
    /// </summary>
    public static string? ReadCaptureDate(string path)
    {
        if (MetadataWriteService.Read(path).TryGetValue(MetadataField.CaptureDate, out var stored) && stored.Length > 0)
            return stored;

        try
        {
            if (!File.Exists(path) || SupportedImageFormats.RequiresGhostscript(path) || SupportedImageFormats.IsArchive(path))
                return null;

            using var image = MagickSafeReader.Ping(path, new MagickReadSettings { FrameIndex = 0, FrameCount = 1 });
            var date = MetadataDate.FromExif(image.GetExifProfile());
            return date.Value is { } value
                ? new CaptureDateText(value.DateTime, date.HasOffset ? value.Offset : null).ToXmp()
                : null;
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            Log.LogDebug(ex, "Could not read the capture date of a {Extension} file", Path.GetExtension(path));
            return null;
        }
    }
}
