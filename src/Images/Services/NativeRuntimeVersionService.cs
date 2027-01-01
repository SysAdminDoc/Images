using System.Text.RegularExpressions;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

public sealed record NativeRuntimeVersions(
    string MagickNetVersion,
    string ImageMagickVersion,
    string SqliteVersion)
{
    public bool ImageMagickSupported => NativeRuntimeVersionService.IsImageMagickVersionSupported(ImageMagickVersion);
    public bool SqliteSupported => SqliteConnectionPolicy.IsRuntimeVersionSupported(SqliteVersion);
    public bool AllSupported => ImageMagickSupported && SqliteSupported;
}

/// <summary>A decoder compiled into Magick.Native, the version it reports and the reviewed floor.</summary>
public sealed record DecoderVersion(string Library, string Reported, string Minimum)
{
    public bool Supported => NativeRuntimeVersionService.IsLibraryVersionAtLeast(Reported, Minimum);

    /// <summary>The number alone ("1.6.0" for "libwebp 1.6.0 [0210]"), or the raw text when there's none.</summary>
    public string DisplayVersion => NativeRuntimeVersionService.TryParseLibraryVersion(Reported, out var version)
        ? version.ToString(3)
        : Reported;
}

/// <summary>
/// Probes the native versions that actually loaded in this process. Package pins alone are not
/// sufficient because both Magick.NET and Microsoft.Data.Sqlite carry native runtime payloads.
/// </summary>
public static partial class NativeRuntimeVersionService
{
    public const string MinimumImageMagickVersion = "7.1.2-2";
    private static readonly Version MinimumImageMagickComparableVersion = new(7, 1, 2, 2);

    /// <summary>
    /// Oldest Ghostscript the app loads. 10.08.1 is the reviewed security maintenance release the
    /// bundle is pinned to; an older copy renders documents inside this process with flaws that
    /// have since been fixed, so it is skipped wherever it was found.
    /// </summary>
    public const string MinimumGhostscriptVersion = "10.08.1";
    private static readonly Version MinimumGhostscriptComparableVersion = new(10, 8, 1);
    private static readonly Lazy<NativeRuntimeVersions> CurrentVersions = new(Probe);
    private static readonly Lazy<IReadOnlyList<DecoderVersion>> CurrentDecoders = new(ProbeDecoders);

    /// <summary>
    /// Decoders inside Magick.Native, read from the coder of a format that uses each one, with the
    /// oldest version this build has been reviewed against. Magick.NET's release notes list only the
    /// libraries a release changed, so the floors are what Magick.NET 15.1.2 loads (libheif 1.23.7 is
    /// also the first release without GHSA-35mc-3887-rr37). AVIF goes through libheif too, and
    /// libde265 is reached through libheif, so neither has a row of its own.
    /// </summary>
    internal static readonly IReadOnlyList<(MagickFormat Format, string Library, string Minimum)> DecoderFloors =
    [
        (MagickFormat.Heic, "libheif", "1.23.7"),
        (MagickFormat.WebP, "libwebp", "1.6.0"),
        (MagickFormat.Jxl, "libjxl", "0.13.0"),
        (MagickFormat.Jpeg, "libjpeg-turbo", "3.2.1"),
        (MagickFormat.Png, "libpng", "1.6.59"),
        (MagickFormat.Tiff, "libtiff", "4.7.2"),
        (MagickFormat.Jp2, "OpenJPEG", "2.5.4"),
        (MagickFormat.Dng, "LibRaw", "0.22.3"),
        (MagickFormat.Exr, "OpenEXR", "3.5.5"),
    ];

    public static NativeRuntimeVersions Current => CurrentVersions.Value;

    public static IReadOnlyList<DecoderVersion> Decoders => CurrentDecoders.Value;

    /// <summary>
    /// Compares the first dotted number in a coder's version text, such as "libwebp 1.6.0 [0210]",
    /// "LIBTIFF, Version 4.7.2" or "0.22.3-Release", with a floor. Text without a number fails.
    /// </summary>
    internal static bool IsLibraryVersionAtLeast(string? reported, string minimum)
        => TryParseLibraryVersion(reported, out var have) &&
           TryParseLibraryVersion(minimum, out var need) &&
           have >= need;

    internal static bool TryParseLibraryVersion(string? value, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var match = LibraryVersionPattern().Match(value);
        if (!match.Success ||
            !int.TryParse(match.Groups[1].Value, out var major) ||
            !int.TryParse(match.Groups[2].Value, out var minor))
        {
            return false;
        }

        var patch = match.Groups[3].Success && int.TryParse(match.Groups[3].Value, out var parsedPatch)
            ? parsedPatch
            : 0;
        version = new Version(major, minor, patch);
        return true;
    }

    public static bool IsImageMagickVersionSupported(string? value)
        => TryParseImageMagickVersion(value, out var parsed) && parsed >= MinimumImageMagickComparableVersion;

    public static bool IsGhostscriptVersionSupported(Version? version)
        => version is not null && version >= MinimumGhostscriptComparableVersion;

    /// <summary>
    /// Reads a Ghostscript version from "10.08.1", "9.26" or an install folder name such as
    /// "gs10.08.1". The result always has three parts, so two parsed versions compare by number
    /// and "10.08.1" ranks above "9.56.1".
    /// </summary>
    internal static bool TryParseGhostscriptVersion(string? value, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var match = GhostscriptVersionPattern().Match(value.Trim());
        if (!match.Success ||
            !int.TryParse(match.Groups[1].Value, out var major) ||
            !int.TryParse(match.Groups[2].Value, out var minor))
        {
            return false;
        }

        var patch = match.Groups[3].Success && int.TryParse(match.Groups[3].Value, out var parsedPatch)
            ? parsedPatch
            : 0;
        version = new Version(major, minor, patch);
        return true;
    }

    /// <summary>Writes a version the way Artifex does: two-digit minor, as in "10.08.1".</summary>
    internal static string FormatGhostscriptVersion(Version version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return $"{version.Major}.{version.Minor:00}.{Math.Max(version.Build, 0)}";
    }

    internal static bool TryParseImageMagickVersion(string? value, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var match = ImageMagickVersionPattern().Match(value);
        if (!match.Success ||
            !int.TryParse(match.Groups[1].Value, out var major) ||
            !int.TryParse(match.Groups[2].Value, out var minor) ||
            !int.TryParse(match.Groups[3].Value, out var patch))
        {
            return false;
        }

        var release = match.Groups[4].Success && int.TryParse(match.Groups[4].Value, out var parsedRelease)
            ? parsedRelease
            : 0;
        version = new Version(major, minor, patch, release);
        return true;
    }

    internal static IReadOnlyList<string> BuildStartupWarnings(NativeRuntimeVersions versions)
    {
        ArgumentNullException.ThrowIfNull(versions);
        var warnings = new List<string>(2);
        if (!versions.ImageMagickSupported)
        {
            warnings.Add(
                Strings.Format(nameof(Strings.NativeRuntimeImageMagickBelowFloorFormat), versions.ImageMagickVersion, MinimumImageMagickVersion));
        }

        if (!versions.SqliteSupported)
        {
            warnings.Add(
                Strings.Format(nameof(Strings.NativeRuntimeSqliteBelowFloorFormat),
                    versions.SqliteVersion,
                    SqliteConnectionPolicy.MinimumRuntimeVersion));
        }

        return warnings;
    }

    private static NativeRuntimeVersions Probe()
    {
        var magickNetVersion = TryProbe(() => MagickNET.Version);
        var imageMagickVersion = TryProbe(() => MagickNET.ImageMagickVersion);
        var sqliteVersion = TryProbe(() =>
        {
            using var connection = SqliteConnectionPolicy.Open("Data Source=:memory:");
            return SqliteConnectionPolicy.GetRuntimeVersion(connection);
        });

        return new NativeRuntimeVersions(magickNetVersion, imageMagickVersion, sqliteVersion);
    }

    private static IReadOnlyList<DecoderVersion> ProbeDecoders()
        => DecoderFloors
            .Select(floor => new DecoderVersion(
                floor.Library,
                TryProbe(() => MagickFormatInfo.Create(floor.Format)?.Version ?? ""),
                floor.Minimum))
            .ToArray();

    private static string TryProbe(Func<string> probe)
    {
        try
        {
            var value = probe();
            return string.IsNullOrWhiteSpace(value) ? Strings.CodecUnknown : value.Trim();
        }
        catch
        {
            return Strings.CodecUnknown;
        }
    }

    [GeneratedRegex(@"(?<!\d)(\d+)\.(\d+)\.(\d+)(?:-(\d+))?", RegexOptions.CultureInvariant)]
    private static partial Regex ImageMagickVersionPattern();

    [GeneratedRegex(@"^(?:gs)?(\d+)\.(\d+)(?:\.(\d+))?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex GhostscriptVersionPattern();

    [GeneratedRegex(@"(?<!\d)(\d+)\.(\d+)(?:\.(\d+))?", RegexOptions.CultureInvariant)]
    private static partial Regex LibraryVersionPattern();
}
