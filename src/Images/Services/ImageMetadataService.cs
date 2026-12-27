using System.Globalization;
using System.IO;
using Images.Localization;
using ImageMagick;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// Read-only photo metadata summary for the viewer details panel. This deliberately stays
/// local and side-effect-free: no metadata writes, no map opens, no file mutation.
/// </summary>
public static class ImageMetadataService
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(ImageMetadataService));

    private static void AddFileNameDate(List<MetadataFact> rows, string path)
    {
        var named = MetadataDate.FromFileName(path);
        if (named.HasValue)
            rows.Add(new MetadataFact(
                Strings.MetadataCaptured,
                string.Format(CultureInfo.CurrentCulture, Strings.MetadataCapturedFromFileNameFormat, named.ToDisplay(CultureInfo.CurrentCulture))));
    }

    public static PhotoMetadata Read(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return PhotoMetadata.Empty;

        if (SupportedImageFormats.RequiresGhostscript(path))
            return PhotoMetadata.Empty;

        try
        {
            using var stream = OpenSharedRead(path);
            using var image = MagickSafeReader.Ping(path, new MagickReadSettings
            {
                FrameIndex = 0,
                FrameCount = 1,
                BackgroundColor = MagickColors.White
            });

            var rows = new List<MetadataFact>(16);
            var exif = image.GetExifProfile();
            if (exif is not null)
            {
                // Taken before any value is read: once the library has parsed the profile it hands
                // back a rewritten copy without the values it set aside.
                var exifBytes = exif.ToByteArray();
                var captured = MetadataDate.FromExif(exif);
                if (captured.HasValue)
                    rows.Add(new MetadataFact(Strings.MetadataCaptured, captured.ToDisplay(CultureInfo.CurrentCulture)));
                else
                    AddFileNameDate(rows, path);

                // ComfyUI borrows these two for its node graph.
                var camera = FormatCamera(
                    Clean(ReadCameraTag(exif, ExifTag.Make)),
                    Clean(ReadCameraTag(exif, ExifTag.Model)));
                if (camera is not null)
                    rows.Add(new MetadataFact(Strings.MetadataCamera, camera));

                var lens = Clean(ReadString(exif, ExifTag.LensModel));
                if (lens is not null)
                    rows.Add(new MetadataFact(Strings.MetadataLens, lens));

                var exposure = FormatExposure(
                    ReadRational(exif, ExifTag.ExposureTime),
                    ReadRational(exif, ExifTag.FNumber),
                    ReadIso(exif));
                if (exposure is not null)
                    rows.Add(new MetadataFact(Strings.MetadataExposure, exposure));

                var focal = FormatFocalLength(
                    ReadRational(exif, ExifTag.FocalLength),
                    ReadUInt16(exif, ExifTag.FocalLengthIn35mmFilm));
                if (focal is not null)
                    rows.Add(new MetadataFact(Strings.MetadataFocal, focal));

                AppendExif31Rows(rows, Exif31MetadataReader.Read(stream, exif.ToByteArray()));

                var latitude = ToDecimalDegrees(
                    ReadRationalArray(exif, ExifTag.GPSLatitude),
                    Clean(ReadString(exif, ExifTag.GPSLatitudeRef)));
                var longitude = ToDecimalDegrees(
                    ReadRationalArray(exif, ExifTag.GPSLongitude),
                    Clean(ReadString(exif, ExifTag.GPSLongitudeRef)));
                if ((latitude is null || longitude is null) && MetadataWriteService.TryReadExifLocation(exifBytes, out var stored))
                    (latitude, longitude) = (stored.Latitude, stored.Longitude);
                // A coordinate that isn't a number or is off the globe gives no row and no map link.
                if (PhotoLocation.TryCreate(latitude, longitude) is { } location)
                    AddLocationRows(rows, location);
            }
            else
            {
                AddFileNameDate(rows, path);
            }

            // V140-135, V140-243: a file can keep its location only in its XMP sidecar, and a JPEG
            // in its own XMP packet too.
            if (!rows.Any(row => row.Location is not null) && XmpLocation(path) is { } xmpLocation)
                AddLocationRows(rows, xmpLocation);

            var extension = Path.GetExtension(path);
            var gainMap = GainMapInspection.Absent;
            if (CanCarryGainMap(extension))
            {
                gainMap = GainMapInspectionService.Inspect(path);
                AppendGainMapRows(rows, gainMap);
            }
            if (extension.Equals(".jxl", StringComparison.OrdinalIgnoreCase))
                AppendJxlRow(rows, JxlInspectionService.Inspect(path));

            var generation = AiGenerationMetadataReader.Read(path, image);
            if (generation.DigitalSourceType is not null)
                rows.Add(new MetadataFact(Strings.MetadataDigitalSourceType, generation.DigitalSourceType));

            return new PhotoMetadata(rows.Count == 0 ? PhotoMetadata.Empty.Rows : rows)
            {
                Description = PhotoDescriptionReader.Read(image),
                GenerationRows = generation.Facts.Count == 0 ? PhotoMetadata.Empty.GenerationRows : generation.Facts,
                GainMap = gainMap
            };
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.LogDebug(ex, "Metadata read failed for {Path}", path);
            return PhotoMetadata.Empty;
        }
    }

    private static FileStream OpenSharedRead(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static void AddLocationRows(List<MetadataFact> rows, PhotoLocation location)
    {
        rows.Add(new MetadataFact(Strings.MetadataGps, location.Display) { Location = location });
        // Named from the bundled GeoNames table; no network request.
        if (ReverseGeocodeService.Shared.Lookup(location.Latitude, location.Longitude) is { } place)
            rows.Add(new MetadataFact(Strings.MetadataPlace, place.Display));
    }

    /// <summary>
    /// The location kept outside EXIF: in the XMP sidecar, where Images and other editors write it
    /// for files that aren't JPEGs, or for a JPEG in its own XMP packet or its sidecar.
    /// </summary>
    private static PhotoLocation? XmpLocation(string path)
        => (MetadataWriteService.WritesEmbedded(path) || File.Exists(SidecarCompanionFiles.SidecarPathFor(path))) &&
           GpsText.TryParse(MetadataWriteService.Read(path).GetValueOrDefault(MetadataField.Location), out var position)
            ? PhotoLocation.TryCreate(position.Latitude, position.Longitude)
            : null;

    private static string? ReadString(IExifProfile profile, ExifTag<string> tag)
        => profile.GetValue(tag)?.Value;

    private static string? ReadCameraTag(IExifProfile profile, ExifTag<string> tag)
        => ReadString(profile, tag) is var value && AiGenerationMetadataReader.IsGraphTag(value) ? null : value;

    private static Rational? ReadRational(IExifProfile profile, ExifTag<Rational> tag)
        => profile.GetValue(tag)?.Value;

    private static Rational[]? ReadRationalArray(IExifProfile profile, ExifTag<Rational[]> tag)
        => profile.GetValue(tag)?.Value;

    private static ushort? ReadUInt16(IExifProfile profile, ExifTag<ushort> tag)
        => profile.GetValue(tag)?.Value;

    internal static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var cleaned = new string(value
            .Select(c => char.IsControl(c) ? ' ' : c)
            .ToArray())
            .Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    private static string? FormatCamera(string? make, string? model)
    {
        if (make is null) return model;
        if (model is null) return make;

        return model.StartsWith(make, StringComparison.OrdinalIgnoreCase)
            ? model
            : $"{make} {model}";
    }

    private static string? FormatExposure(Rational? shutter, Rational? aperture, string? iso)
    {
        var parts = new List<string>(3);

        var shutterText = FormatShutter(shutter);
        if (shutterText is not null) parts.Add(shutterText);

        var apertureText = FormatAperture(aperture);
        if (apertureText is not null) parts.Add(apertureText);

        if (iso is not null) parts.Add(iso);

        return parts.Count == 0 ? null : string.Join("  ·  ", parts);
    }

    private static string? FormatShutter(Rational? value)
    {
        if (value is null) return null;

        var seconds = value.Value.ToDouble();
        if (seconds <= 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
            return null;

        if (seconds >= 1)
            return Strings.Format(nameof(Strings.MetadataShutterSecondsFormat), seconds);

        var denominator = (int)Math.Round(1 / seconds);
        return denominator <= 0
            ? null
            : Strings.Format(nameof(Strings.MetadataShutterFractionFormat), denominator);
    }

    private static string? FormatAperture(Rational? value)
    {
        if (value is null) return null;
        var f = value.Value.ToDouble();
        return f > 0 && !double.IsNaN(f) && !double.IsInfinity(f)
            ? $"f/{f:0.#}"
            : null;
    }

    private static string? ReadIso(IExifProfile profile)
        => ExifIso.Read(profile) is { } iso ? Strings.Format(nameof(Strings.MetadataIsoFormat), iso) : null;

    private static string? FormatFocalLength(Rational? focalLength, ushort? focalLength35mm)
    {
        var focal = focalLength?.ToDouble();
        if (focal is null || focal <= 0 || double.IsNaN(focal.Value) || double.IsInfinity(focal.Value))
            return focalLength35mm is > 0
                ? Strings.Format(nameof(Strings.MetadataFocalEquivalentFormat), focalLength35mm.Value)
                : null;

        var text = Strings.Format(nameof(Strings.MetadataFocalMillimetersFormat), focal.Value);
        return focalLength35mm is > 0
            ? Strings.Format(nameof(Strings.MetadataFocalWithEquivalentFormat), text, focalLength35mm.Value)
            : text;
    }

    private static void AppendExif31Rows(List<MetadataFact> rows, Exif31Metadata? metadata)
    {
        if (metadata is null)
            return;

        if (metadata.LearningUses.Count > 0)
        {
            var values = metadata.LearningUses
                .Take(8)
                .Select(item => Strings.Format(
                    nameof(Strings.MetadataLearningUseEntryFormat),
                    FormatLearningUsage(item.Usage),
                    FormatLearningIntention(item.Intention)))
                .ToList();
            if (metadata.LearningUses.Count > values.Count)
            {
                values.Add(Strings.Format(
                    nameof(Strings.MetadataMoreItemsFormat),
                    metadata.LearningUses.Count - values.Count));
            }

            rows.Add(new MetadataFact(Strings.MetadataLearningUse, string.Join("; ", values)));
        }
        else if (metadata.LearningUseInvalid)
        {
            rows.Add(new MetadataFact(Strings.MetadataLearningUse, Strings.MetadataInvalidValue));
        }

        if (metadata.Development is { } development)
        {
            rows.Add(new MetadataFact(
                Strings.MetadataDevelopment,
                Strings.Format(
                    nameof(Strings.MetadataDevelopmentFormat),
                    FormatDevelopmentCharacteristic(development.Characteristic),
                    FormatFactoryDifference(development.FactoryDifference))));
        }

        if (metadata.DevelopmentDescription is not null)
        {
            rows.Add(new MetadataFact(
                Strings.MetadataDevelopmentDescription,
                metadata.DevelopmentDescription));
        }

        AppendCorrectionRow(rows, Strings.MetadataDistortionCorrection, metadata.DistortionCorrection);
        AppendCorrectionRow(rows, Strings.MetadataChromaticAberrationCorrection, metadata.ChromaticAberrationCorrection);
        AppendCorrectionRow(rows, Strings.MetadataShadingCorrection, metadata.ShadingCorrection);

        if (metadata.NoiseReduction.HasValue)
        {
            rows.Add(new MetadataFact(
                Strings.MetadataNoiseReduction,
                metadata.NoiseReduction.Value switch
                {
                    0 => Strings.MetadataCorrectionNotApplied,
                    1 => Strings.MetadataNoiseReductionLow,
                    2 => Strings.MetadataNoiseReductionNormal,
                    3 => Strings.MetadataNoiseReductionHigh,
                    var value => FormatUnknown(value)
                }));
        }
    }

    private static void AppendGainMapRows(List<MetadataFact> rows, GainMapInspection gainMap)
    {
        if (!gainMap.Present)
            return;

        var flavor = gainMap.Flavor switch
        {
            GainMapFlavor.UltraHdr => Strings.MetadataGainMapUltraHdr,
            GainMapFlavor.AppleGainMap => Strings.MetadataGainMapApple,
            GainMapFlavor.Iso21496 => Strings.MetadataGainMapIso21496,
            _ => Strings.MetadataGainMapMetadata,
        };

        rows.Add(new MetadataFact(
            Strings.MetadataGainMap,
            gainMap.Version is { Length: > 0 } version
                ? Strings.Format(nameof(Strings.MetadataGainMapWithVersionFormat), flavor, version)
                : flavor));

        if (gainMap.MinBoostStops is { } min && gainMap.MaxBoostStops is { } max)
        {
            rows.Add(new MetadataFact(
                Strings.MetadataGainMapBoost,
                Strings.Format(nameof(Strings.MetadataGainMapBoostFormat), min, max)));
        }
    }

    // Only formats that actually carry ISO/UltraHDR/Apple gain maps are byte-scanned, so the
    // details read stays cheap for large TIFF/PNG/RAW files that never contain one.
    private static bool CanCarryGainMap(string extension) => extension.ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".jpe" or ".jfif" or ".jif" or ".heic" or ".heif" or ".hif"
            or ".avif" or ".jxl" or ".dng" => true,
        _ => false,
    };

    private static void AppendJxlRow(List<MetadataFact> rows, JxlInspection jxl)
    {
        if (!jxl.IsJxl)
            return;

        var detail = jxl.Kind switch
        {
            JxlContainerKind.JpegTranscode => Strings.MetadataJxlJpegTranscode,
            JxlContainerKind.Container => Strings.MetadataJxlContainer,
            _ => Strings.MetadataJxlCodestream,
        };

        rows.Add(new MetadataFact(Strings.MetadataJxl, detail));
    }

    private static void AppendCorrectionRow(List<MetadataFact> rows, string label, ushort? value)
    {
        if (!value.HasValue)
            return;

        rows.Add(new MetadataFact(
            label,
            value.Value switch
            {
                0 => Strings.MetadataCorrectionNotApplied,
                1 => Strings.MetadataCorrectionApplied,
                var unknown => FormatUnknown(unknown)
            }));
    }

    private static string FormatLearningUsage(ushort value) => value switch
    {
        0 => Strings.MetadataLearningUseOther,
        1 => Strings.MetadataLearningUseNonGenerative,
        2 => Strings.MetadataLearningUseGenerative,
        3 => Strings.MetadataLearningUseDataMining,
        4 => Strings.MetadataLearningUseFoundationModel,
        _ => Strings.Format(nameof(Strings.MetadataUnknownUseFormat), value)
    };

    private static string FormatLearningIntention(ushort value) => value switch
    {
        0 => Strings.MetadataLearningIntentOptOut,
        1 => Strings.MetadataLearningIntentOptIn,
        2 => Strings.MetadataLearningIntentUnspecified,
        _ => FormatUnknown(value)
    };

    private static string FormatDevelopmentCharacteristic(byte value) => value switch
    {
        1 => Strings.MetadataDevelopmentAccurate,
        2 => Strings.MetadataDevelopmentSmallDifferences,
        4 => Strings.MetadataDevelopmentExtremeDifferences,
        _ => FormatUnknown(value)
    };

    private static string FormatFactoryDifference(byte value) => value switch
    {
        1 => Strings.MetadataDevelopmentFactoryDefaults,
        2 => Strings.MetadataDevelopmentNotFactoryDefaults,
        4 => Strings.MetadataDevelopmentFactoryUnknown,
        _ => FormatUnknown(value)
    };

    private static string FormatUnknown(ushort value)
        => Strings.Format(nameof(Strings.MetadataUnknownValueFormat), value);

    private static double? ToDecimalDegrees(Rational[]? dms, string? reference)
    {
        if (dms is not { Length: >= 3 })
            return null;

        var degrees = dms[0].ToDouble();
        var minutes = dms[1].ToDouble();
        var seconds = dms[2].ToDouble();
        if (degrees < 0 || minutes < 0 || seconds < 0 || minutes >= 60 || seconds >= 60)
            return null;

        var value = degrees + (minutes / 60d) + (seconds / 3600d);

        if (double.IsNaN(value) || double.IsInfinity(value))
            return null;

        if (reference is not null && (reference.Equals("S", StringComparison.OrdinalIgnoreCase) ||
                                      reference.Equals("W", StringComparison.OrdinalIgnoreCase)))
        {
            value *= -1;
        }

        return value;
    }
}

public sealed record PhotoMetadata(IReadOnlyList<MetadataFact> Rows)
{
    public static PhotoMetadata Empty { get; } = new(Array.Empty<MetadataFact>());

    public PhotoDescription Description { get; init; } = PhotoDescription.Empty;

    /// <summary>What an image generator wrote about how it made the picture.</summary>
    public IReadOnlyList<GenerationFact> GenerationRows { get; init; } = Array.Empty<GenerationFact>();

    public GainMapInspection GainMap { get; init; } = GainMapInspection.Absent;
}

public sealed record MetadataFact(string Label, string Value)
{
    /// <summary>The place a coordinates row stands for, which its copy, map and strip buttons act on; null on other rows.</summary>
    public PhotoLocation? Location { get; init; }

    public bool HasLocation => Location is not null;
}

/// <summary>One value from the generation details. <paramref name="Value"/> is what the copy button copies.</summary>
public sealed record GenerationFact(string Label, string Value, bool IsTruncated = false)
{
    private const int MaxPreviewLength = 1000;

    /// <summary>The start of the text. Laying out a whole 256 KB prompt would stall the panel.</summary>
    public string Preview { get; } = Value.Length <= MaxPreviewLength
        ? Value
        : string.Concat(Value.AsSpan(0, char.IsHighSurrogate(Value[MaxPreviewLength - 1]) ? MaxPreviewLength - 1 : MaxPreviewLength), "…");

    public string Notice => IsTruncated ? Strings.MetadataGenerationTruncated : "";

    public string CopyLabel => Strings.Format(nameof(Strings.MetadataGenerationCopyFormat), Label);
}
