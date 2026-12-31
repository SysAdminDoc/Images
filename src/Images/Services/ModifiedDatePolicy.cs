using System.IO;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// "Keep the original modified date" (V140-227). An in-place save, a lossless rotate or crop and a
/// batch overwrite stamp the current time unless this is on; then the file keeps the date it had,
/// so an old scan with no capture date doesn't jump to today in a date sort.
/// </summary>
public static class ModifiedDatePolicy
{
    /// <summary>Tests turn it on for their own flow only, so parallel tests keep the setting's value.</summary>
    internal static readonly AsyncLocal<bool?> TestOverride = new();

    // Read on every save, so a change in Settings or an imported settings file applies at once.
    private static bool IsOn() => TestOverride.Value ?? SettingsService.Instance.GetBool(Keys.KeepModifiedDate, false);

    /// <summary>Called before the write: the date to put back, or null to stamp the current time.</summary>
    public static DateTime? Capture(string path)
        => IsOn() && File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;

    /// <summary>For tests: sets a file's modified date in place of <see cref="File.SetLastWriteTimeUtc"/>.</summary>
    internal static readonly AsyncLocal<Action<string, DateTime>?> SetLastWriteForTests = new();

    /// <summary>
    /// Called after the write. A kept date stays in the same second but moves by its fraction, so
    /// the thumbnail cache, which is keyed on the exact time, still sees that the pixels changed;
    /// the catalog compares whole seconds and is told directly. The write is done by then, so a
    /// date that can't be set (antivirus or a thumbnailer holding the new file) is logged and the
    /// write still counts as done (V140-348).
    /// </summary>
    public static void Stamp(string path, DateTime? kept)
    {
        var date = kept is { } original ? SameSecondButDifferent(original) : DateTime.UtcNow;
        try
        {
            (SetLastWriteForTests.Value ?? File.SetLastWriteTimeUtc)(path, date);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Get(nameof(ModifiedDatePolicy)).LogWarning(ex, "Saved {Path}, but couldn't set its modified date", path);
            return;
        }

        if (kept is not null)
            CatalogService.MarkChangedInExisting(path);
    }

    internal static DateTime SameSecondButDifferent(DateTime original)
    {
        var fraction = original.Ticks % TimeSpan.TicksPerSecond;
        return new DateTime(original.Ticks - fraction + (fraction == 0 ? 1 : 0), DateTimeKind.Utc);
    }
}
