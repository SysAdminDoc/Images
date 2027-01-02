using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Xml.Linq;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public sealed record AssetSmartFilterItem(
    string Path,
    string FileName,
    string Folder,
    string Extension,
    string Format,
    long Length,
    DateTimeOffset ModifiedUtc,
    int? Width,
    int? Height,
    string Orientation,
    string DimensionBucket,
    string DateBucket,
    bool IsDuplicate,
    int? Rating,
    IReadOnlyList<string> Tags,
    string Palette)
{
    public string DuplicateStatus => IsDuplicate ? Strings.AssetSmartFilterDuplicate : Strings.AssetSmartFilterUnique;

    public string? CameraMake { get; init; }

    /// <summary>"screenshot", "receipt", "document" or null (V40-41).</summary>
    public string? ContentKind { get; init; }

    public string? CameraModel { get; init; }

    public string? LensModel { get; init; }

    public int? Iso { get; init; }

    public double? Latitude { get; init; }

    public double? Longitude { get; init; }

    /// <summary>The sidecar's <c>xmp:Label</c> when it is one of the five color labels.</summary>
    public string? ColorLabel { get; init; }

    /// <summary>Face regions (MWG <c>Type</c> Face) saved in the sidecar.</summary>
    public int FaceCount { get; init; }

    /// <summary>The EXIF capture time, or null when the file has none.</summary>
    public DateTimeOffset? CapturedUtc { get; init; }

    /// <summary>Minutes east of UTC <see cref="CapturedUtc"/> was written in, when known.</summary>
    public int? CapturedOffsetMinutes { get; init; }

    /// <summary>
    /// False when the file's metadata couldn't be read (online only, held back, unreadable), so a
    /// missing capture date or place there is unknown rather than absent.
    /// </summary>
    public bool MetadataRead { get; init; } = true;

    public bool HasLocation => Latitude is not null && Longitude is not null;

    /// <summary>Read and found with no keywords.</summary>
    public bool LacksTags => Tags.Count == 0;

    /// <summary>Read and found with no GPS position.</summary>
    public bool LacksLocation => MetadataRead && !HasLocation;

    /// <summary>Read and found with no EXIF capture date.</summary>
    public bool LacksCaptureDate => MetadataRead && CapturedUtc is null;
}

public sealed record AssetSmartFilterResult(
    IReadOnlyList<AssetSmartFilterItem> Items,
    string Summary,
    bool HasStructuredFilters,
    IReadOnlyList<string> ActiveFilters);

public static class AssetSmartFilterService
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(AssetSmartFilterService));

    /// <param name="readPalette">Reading the main color decodes every picture. Skip it when no rule asks for it.</param>
    /// <param name="findDuplicates">Finding copies reads every file that shares its size with another one.</param>
    public static IReadOnlyList<AssetSmartFilterItem> BuildIndex(
        IEnumerable<string> paths,
        DateTimeOffset? now = null,
        bool readPalette = true,
        bool findDuplicates = true,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, CatalogContentKindState>? contentKinds = null)
    {
        ArgumentNullException.ThrowIfNull(paths);

        var snapshots = paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return TryCreateSnapshot(path);
            })
            .Where(snapshot => snapshot is not null)
            .Select(snapshot => snapshot!)
            .DistinctBy(snapshot => snapshot.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var duplicatePaths = findDuplicates ? FindDuplicatePaths(snapshots, cancellationToken) : [];
        var timestamp = now ?? DateTimeOffset.Now;

        var items = new List<AssetSmartFilterItem>(snapshots.Count);
        var read = readPalette ? BrowseRead.Palette : BrowseRead.Header;
        foreach (var batch in snapshots.Chunk(DecodeHostProtocol.MaxBatch))
        {
            var facts = ViewDecoder.ReadBatch(batch.Select(s => new BrowseFile(s.Path, read)).ToArray(), cancellationToken);
            for (var i = 0; i < batch.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(items.Count + 1);
                var snapshot = batch[i];
                items.Add(BuildItem(snapshot, duplicatePaths.Contains(snapshot.Path), timestamp, facts[i], contentKinds));
            }
        }
        return items;
    }

    public static AssetSmartFilterResult Filter(
        IReadOnlyList<AssetSmartFilterItem> index,
        string query)
    {
        ArgumentNullException.ThrowIfNull(index);

        var parsed = ParsedSmartFilterQuery.Parse(query);
        if (parsed.IsEmpty)
            return new AssetSmartFilterResult(index, "", false, []);

        var items = index
            .Where(parsed.Matches)
            .ToList();
        return new AssetSmartFilterResult(
            items,
            parsed.Summary,
            parsed.HasStructuredFilters,
            parsed.ActiveFilters);
    }

    private static FileSnapshot? TryCreateSnapshot(string path)
    {
        try
        {
            var fullPath = System.IO.Path.GetFullPath(path);
            if (!File.Exists(fullPath))
                return null;

            var info = new FileInfo(fullPath);
            return new FileSnapshot(
                fullPath,
                info.Name,
                info.Directory?.FullName ?? "",
                NormalizeToken(info.Extension.TrimStart('.')),
                info.Length,
                new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.LogDebug(ex, "Could not index asset smart-filter path {Path}", path);
            return null;
        }
    }

    private static AssetSmartFilterItem BuildItem(
        FileSnapshot snapshot,
        bool isDuplicate,
        DateTimeOffset now,
        BrowseFacts facts,
        IReadOnlyDictionary<string, CatalogContentKindState>? contentKinds = null)
    {
        var signals = facts.Header is { } header
            ? new ImageSignals(header.UprightSize.Width, header.UprightSize.Height, facts.Palette, header.Exif)
            : ImageSignals.Empty;
        var sidecar = ReadSidecarFacts(snapshot.Path);
        // The catalog's guess wins, a cleared one included; a file it hasn't seen can still be a screenshot.
        var contentKind = contentKinds is not null && contentKinds.TryGetValue(snapshot.Path, out var known)
            ? known.Kind
            : signals.Width is { } width && signals.Height is { } height
                ? ContentKindClassifier.Classify(snapshot.Path, width, height, FormatForExtension(snapshot.Extension), signals.Exif.CameraMake is not null, palette: null, readText: null)
                : null;

        return new AssetSmartFilterItem(
            snapshot.Path,
            snapshot.FileName,
            snapshot.Folder,
            snapshot.Extension,
            FormatForExtension(snapshot.Extension),
            snapshot.Length,
            snapshot.ModifiedUtc,
            signals.Width,
            signals.Height,
            OrientationFor(signals.Width, signals.Height),
            DimensionBucketFor(signals.Width, signals.Height),
            DateBucketFor(snapshot.ModifiedUtc, now),
            isDuplicate,
            sidecar.Rating,
            sidecar.Tags,
            signals.Palette ?? "unknown")
        {
            CameraMake = signals.Exif.CameraMake,
            CameraModel = signals.Exif.CameraModel,
            LensModel = signals.Exif.LensModel,
            Iso = signals.Exif.Iso,
            Latitude = signals.Exif.Latitude,
            Longitude = signals.Exif.Longitude,
            CapturedUtc = signals.Exif.CapturedUtc,
            CapturedOffsetMinutes = signals.Exif.CapturedOffsetMinutes,
            MetadataRead = !ReferenceEquals(signals, ImageSignals.Empty),
            ColorLabel = sidecar.Label,
            FaceCount = sidecar.FaceCount,
            ContentKind = contentKind
        };
    }

    /// <summary>
    /// V140-383: <c>taken:2019</c>, <c>taken:2019-06</c>, <c>taken:2019-06-14</c> and <c>taken:2019..2021</c>
    /// as the days they cover on the camera's clock, from <paramref name="start"/> up to but not
    /// including <paramref name="end"/>. The folder filter and the catalog search both read it.
    /// </summary>
    internal static bool TryParseTaken(string value, out DateTime start, out DateTime end)
    {
        var dots = value.IndexOf("..", StringComparison.Ordinal);
        if (dots < 0)
            return TryParseTakenPeriod(value, out start, out end);

        if (TryParseTakenPeriod(value[..dots], out start, out _) &&
            TryParseTakenPeriod(value[(dots + 2)..], out var last, out end) &&
            last >= start)
        {
            return true;
        }

        start = end = default;
        return false;
    }

    private static bool TryParseTakenPeriod(string value, out DateTime start, out DateTime end)
    {
        var format = value.Length switch { 4 => "yyyy", 7 => "yyyy-MM", 10 => "yyyy-MM-dd", _ => null };
        if (format is null ||
            !DateTime.TryParseExact(value, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out start) ||
            start.Year >= 9999)
        {
            start = end = default;
            return false;
        }

        end = value.Length switch { 4 => start.AddYears(1), 7 => start.AddMonths(1), _ => start.AddDays(1) };
        return true;
    }

    /// <summary>The clock time a photo was taken at: in the offset it was written with, else this PC's zone.</summary>
    internal static DateTime CaptureClockTime(DateTimeOffset captured, int? offsetMinutes)
        => offsetMinutes is { } minutes
            ? captured.UtcDateTime.AddMinutes(minutes)
            : captured.ToLocalTime().DateTime;

    internal static string ClassifyPalette(byte red, byte green, byte blue)
    {
        var max = Math.Max(red, Math.Max(green, blue));
        var min = Math.Min(red, Math.Min(green, blue));
        var brightness = max / 255d;

        if (brightness < 0.18)
            return "dark";

        var saturation = max == 0 ? 0 : (max - min) / (double)max;
        if (saturation < 0.18)
            return brightness > 0.82 ? "light" : "gray";

        var hue = Hue(red, green, blue, max, min);
        return hue switch
        {
            < 15 or >= 345 => "red",
            < 45 => "orange",
            < 70 => "yellow",
            < 155 => "green",
            < 190 => "cyan",
            < 250 => "blue",
            < 285 => "purple",
            _ => "pink"
        };
    }

    private static double Hue(byte red, byte green, byte blue, byte max, byte min)
    {
        var delta = max - min;
        if (delta == 0)
            return 0;

        double hue;
        if (max == red)
            hue = 60d * (((green - blue) / (double)delta) % 6d);
        else if (max == green)
            hue = 60d * (((blue - red) / (double)delta) + 2d);
        else
            hue = 60d * (((red - green) / (double)delta) + 4d);

        return hue < 0 ? hue + 360d : hue;
    }

    private static string OrientationFor(int? width, int? height)
    {
        if (width is null || height is null || width <= 0 || height <= 0)
            return "unknown";
        if (Math.Abs(width.Value - height.Value) <= Math.Max(width.Value, height.Value) * 0.03)
            return "square";
        return width > height ? "landscape" : "portrait";
    }

    private static string DimensionBucketFor(int? width, int? height)
    {
        if (width is null || height is null || width <= 0 || height <= 0)
            return "unknown";

        var megapixels = width.Value * (height.Value / 1_000_000d);
        return megapixels switch
        {
            < 1 => "tiny",
            < 4 => "small",
            < 12 => "medium",
            _ => "large"
        };
    }

    private static string DateBucketFor(DateTimeOffset modifiedUtc, DateTimeOffset now)
    {
        var age = now.UtcDateTime - modifiedUtc.UtcDateTime;
        if (age < TimeSpan.Zero)
            age = TimeSpan.Zero;

        if (age < TimeSpan.FromDays(1))
            return "today";
        if (age <= TimeSpan.FromDays(7))
            return "week";
        if (age <= TimeSpan.FromDays(31))
            return "month";
        return modifiedUtc.LocalDateTime.Year == now.LocalDateTime.Year ? "year" : "older";
    }

    private static string FormatForExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return "unknown";

        var normalized = "." + extension.TrimStart('.').ToLowerInvariant();
        return SupportedImageFormats.FamilyLabelForExtension(normalized) ?? extension.ToUpperInvariant();
    }

    private static SidecarFacts ReadSidecarFacts(string path)
    {
        var rating = (int?)null;
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var label = (string?)null;
        var faceCount = (int?)null;

        foreach (var sidecar in SidecarPaths(path))
        {
            if (!File.Exists(sidecar))
                continue;

            try
            {
                var document = BoundedXmlReader.Load(sidecar, LoadOptions.None);
                foreach (var attribute in document.Descendants().Attributes())
                {
                    if (attribute.Name.LocalName.Equals("Rating", StringComparison.OrdinalIgnoreCase))
                        rating ??= ParseRating(attribute.Value);
                    else if (attribute.Name == XmpLabel)
                        label ??= NormalizeLabel(attribute.Value);
                }

                faceCount ??= CountFaceRegions(document);

                foreach (var element in document.Descendants())
                {
                    var localName = element.Name.LocalName;
                    var value = (element.Value ?? "").Trim();
                    if (string.IsNullOrWhiteSpace(value))
                        continue;

                    if (localName.Equals("Rating", StringComparison.OrdinalIgnoreCase))
                    {
                        rating ??= ParseRating(value);
                        continue;
                    }

                    if (element.Name == XmpLabel)
                    {
                        label ??= NormalizeLabel(value);
                        continue;
                    }

                    if (IsKeywordElement(element))
                        AddTagValues(tags, value);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or System.Xml.XmlException)
            {
                Log.LogDebug(ex, "Could not read smart-filter sidecar {Path}", sidecar);
            }
        }

        return new SidecarFacts(rating, tags.OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase).ToList(), label, faceCount ?? 0);
    }

    private static readonly XName XmpLabel = XName.Get("Label", "http://ns.adobe.com/xap/1.0/");
    private static readonly XNamespace MwgRegions = "http://www.metadataworkinggroup.com/schemas/regions/";
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";

    private static string? NormalizeLabel(string value)
        => PhotoFlagSidecar.TryNormalizeLabel(value, out var label) ? label : null;

    /// <summary>Counts MWG regions whose type is Face. Null when the sidecar has no region list.</summary>
    private static int? CountFaceRegions(XDocument document)
    {
        var lists = document.Descendants(MwgRegions + "RegionList").ToList();
        if (lists.Count == 0)
            return null;

        return lists
            .SelectMany(list => list.Elements().Elements(Rdf + "li"))
            .Count(region =>
                string.Equals(
                    ((string?)region.Attribute(MwgRegions + "Type") ?? (string?)region.Element(MwgRegions + "Type"))?.Trim(),
                    "Face",
                    StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> SidecarPaths(string path)
    {
        yield return path + ".xmp";

        // photo.xmp only when it is this picture's: beside a RAW file it holds the RAW's metadata.
        if (SidecarCompanionFiles.FindStemSidecar(path) is { } stemSidecar)
            yield return stemSidecar;
    }

    private static int? ParseRating(string value)
    {
        return int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, -1, 5)
            : null;
    }

    private static bool IsKeywordElement(XElement element)
    {
        var localName = element.Name.LocalName;
        if (localName.Contains("keyword", StringComparison.OrdinalIgnoreCase) ||
            localName.Contains("subject", StringComparison.OrdinalIgnoreCase) ||
            localName.Contains("tag", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!localName.Equals("li", StringComparison.OrdinalIgnoreCase))
            return false;

        return element.Ancestors().Any(ancestor =>
        {
            var name = ancestor.Name.LocalName;
            return name.Contains("keyword", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("subject", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("tag", StringComparison.OrdinalIgnoreCase);
        });
    }

    private static void AddTagValues(HashSet<string> tags, string value)
    {
        foreach (var part in value.Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var normalized = part.Trim();
            if (!string.IsNullOrWhiteSpace(normalized))
                tags.Add(normalized);
        }
    }

    private static HashSet<string> FindDuplicatePaths(IReadOnlyList<FileSnapshot> snapshots, CancellationToken cancellationToken)
    {
        var duplicatePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var sameLength in snapshots.Where(snapshot => snapshot.Length > 0).GroupBy(snapshot => snapshot.Length))
        {
            var group = sameLength.ToList();
            if (group.Count < 2)
                continue;

            var byHash = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var snapshot in group)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var hash = TryHash(snapshot.Path);
                if (hash is null)
                    continue;

                if (!byHash.TryGetValue(hash, out var paths))
                {
                    paths = [];
                    byHash[hash] = paths;
                }

                paths.Add(snapshot.Path);
            }

            foreach (var duplicateGroup in byHash.Values.Where(paths => paths.Count > 1))
            {
                foreach (var path in duplicateGroup)
                    duplicatePaths.Add(path);
            }
        }

        return duplicatePaths;
    }

    private static string? TryHash(string path)
    {
        if (CloudFileState.IsOnlineOnly(path))
            return null;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.LogDebug(ex, "Could not hash smart-filter duplicate candidate {Path}", path);
            return null;
        }
    }

    private static string NormalizeToken(string value)
        => value.Trim().TrimStart('.').ToLowerInvariant();

    private sealed record FileSnapshot(
        string Path,
        string FileName,
        string Folder,
        string Extension,
        long Length,
        DateTimeOffset ModifiedUtc);

    private sealed record ImageSignals(int? Width, int? Height, string? Palette, CatalogExifFacts Exif)
    {
        public static ImageSignals Empty { get; } = new(null, null, null, CatalogExifFacts.Empty);
    }

    private sealed record SidecarFacts(int? Rating, IReadOnlyList<string> Tags, string? Label, int FaceCount);

    private sealed class ParsedSmartFilterQuery
    {
        private readonly List<string> _textTerms = [];
        private readonly List<string> _formats = [];
        private readonly List<string> _folders = [];
        private readonly List<string> _orientations = [];
        private readonly List<string> _dimensions = [];
        private readonly List<string> _dates = [];
        private readonly List<(string Text, DateTime Start, DateTime End)> _taken = [];
        private readonly List<string> _palettes = [];
        private readonly List<string> _tags = [];
        private readonly List<RatingFilter> _ratings = [];
        private bool? _duplicate;
        private bool _noTags;
        private bool? _location;
        private bool _noCaptureDate;

        public bool IsEmpty =>
            _textTerms.Count == 0 &&
            _formats.Count == 0 &&
            _folders.Count == 0 &&
            _orientations.Count == 0 &&
            _dimensions.Count == 0 &&
            _dates.Count == 0 &&
            _taken.Count == 0 &&
            _palettes.Count == 0 &&
            _tags.Count == 0 &&
            _ratings.Count == 0 &&
            _duplicate is null &&
            !_noTags &&
            _location is null &&
            !_noCaptureDate;

        public bool HasStructuredFilters => ActiveFilters.Count > 0;

        public IReadOnlyList<string> ActiveFilters
        {
            get
            {
                var filters = new List<string>();
                AddFilter(filters, Strings.AssetSmartFilterFormatLabel, _formats);
                AddFilter(filters, Strings.AssetSmartFilterFolder, _folders);
                AddFilter(filters, Strings.AssetSmartFilterOrientation, _orientations);
                AddFilter(filters, Strings.AssetSmartFilterDimensions, _dimensions);
                AddFilter(filters, Strings.AssetSmartFilterDate, _dates);
                AddFilter(filters, Strings.AssetSmartFilterTaken, _taken.Select(span => span.Text).ToList());
                if (_noCaptureDate)
                    filters.Add(Strings.AssetSmartFilterDateNone);
                AddFilter(filters, Strings.AssetSmartFilterPalette, _palettes);
                AddFilter(filters, Strings.AssetSmartFilterTag, _tags);
                if (_noTags)
                    filters.Add(Strings.AssetSmartFilterTagNone);
                if (_location is not null)
                    filters.Add(_location.Value ? Strings.AssetSmartFilterLocationAny : Strings.AssetSmartFilterLocationNone);
                if (_ratings.Count > 0)
                    filters.Add(Strings.AssetSmartFilterRating);
                if (_duplicate is not null)
                    filters.Add(_duplicate.Value ? Strings.AssetSmartFilterDuplicates : Strings.AssetSmartFilterUnique);
                return filters;
            }
        }

        public string Summary => string.Join(" · ", ActiveFilters);

        public static ParsedSmartFilterQuery Parse(string query)
        {
            var parsed = new ParsedSmartFilterQuery();
            foreach (var term in SplitTerms(query))
            {
                var separator = term.IndexOf(':');
                if (separator <= 0 || separator == term.Length - 1)
                {
                    parsed._textTerms.Add(term);
                    continue;
                }

                var key = NormalizeToken(term[..separator]);
                var value = term[(separator + 1)..].Trim();
                parsed.AddStructuredTerm(key, value);
            }

            return parsed;
        }

        public bool Matches(AssetSmartFilterItem item)
        {
            return MatchesText(item) &&
                   MatchesAny(_formats, item.Extension, item.Format) &&
                   MatchesContains(_folders, item.Folder, System.IO.Path.GetFileName(item.Folder)) &&
                   MatchesAny(_orientations, item.Orientation) &&
                   MatchesDimensions(item) &&
                   MatchesAny(_dates, item.DateBucket) &&
                   MatchesTaken(item) &&
                   MatchesAny(_palettes, item.Palette) &&
                   MatchesTags(item) &&
                   MatchesRating(item) &&
                   (_duplicate is null || item.IsDuplicate == _duplicate.Value) &&
                   (!_noTags || item.LacksTags) &&
                   (_location is null || (_location.Value ? item.HasLocation : item.LacksLocation)) &&
                   (!_noCaptureDate || item.LacksCaptureDate);
        }

        private void AddStructuredTerm(string key, string value)
        {
            var normalized = NormalizeToken(value);
            if (string.IsNullOrWhiteSpace(normalized))
                return;

            switch (key)
            {
                case "format":
                case "type":
                case "ext":
                    _formats.Add(normalized);
                    break;
                case "folder":
                case "path":
                    _folders.Add(normalized);
                    break;
                case "orientation":
                case "orient":
                    _orientations.Add(normalized);
                    break;
                case "dimensions":
                case "dimension":
                case "size":
                    _dimensions.Add(normalized);
                    break;
                case "date" when normalized is "none" or "missing":
                case "taken" when normalized is "none" or "missing":
                    _noCaptureDate = true;
                    break;
                case "taken" when TryParseTaken(normalized, out var takenStart, out var takenEnd):
                    _taken.Add((normalized, takenStart, takenEnd));
                    break;
                case "date":
                case "modified":
                case "created":
                    _dates.Add(NormalizeDateAlias(normalized));
                    break;
                case "location":
                case "gps":
                case "place":
                    _location = normalized is "none" or "missing" or "no" ? false : ParseBool(normalized) ?? true;
                    break;
                case "palette":
                case "color":
                case "colour":
                    _palettes.Add(normalized);
                    break;
                case "tag" when normalized is "none" or "missing":
                case "keyword" when normalized is "none" or "missing":
                    _noTags = true;
                    break;
                case "tag":
                case "keyword":
                    _tags.Add(normalized);
                    break;
                case "rating":
                case "stars":
                    _ratings.Add(RatingFilter.Parse(normalized));
                    break;
                case "duplicate":
                case "dupe":
                case "duplicates":
                    _duplicate = ParseBool(normalized);
                    break;
                default:
                    _textTerms.Add(value);
                    break;
            }
        }

        private bool MatchesText(AssetSmartFilterItem item)
        {
            if (_textTerms.Count == 0)
                return true;

            return _textTerms.All(term =>
                Contains(item.FileName, term) ||
                Contains(item.Path, term) ||
                Contains(item.Format, term) ||
                Contains(item.Orientation, term) ||
                Contains(item.DimensionBucket, term) ||
                Contains(item.DateBucket, term) ||
                Contains(item.Palette, term) ||
                item.Tags.Any(tag => Contains(tag, term)));
        }

        // Any one taken: span matches, the way any one date: bucket does.
        private bool MatchesTaken(AssetSmartFilterItem item)
        {
            if (_taken.Count == 0)
                return true;
            if (item.CapturedUtc is not { } captured)
                return false;

            var clock = CaptureClockTime(captured, item.CapturedOffsetMinutes);
            return _taken.Any(span => clock >= span.Start && clock < span.End);
        }

        private bool MatchesDimensions(AssetSmartFilterItem item)
        {
            if (_dimensions.Count == 0)
                return true;

            return _dimensions.Any(dimension =>
            {
                if (dimension.Equals(item.DimensionBucket, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (dimension is "wide" && item is { Width: not null, Height: not null } && item.Width.Value >= item.Height.Value * 1.75)
                    return true;
                if (dimension is "tall" && item is { Width: not null, Height: not null } && item.Height.Value >= item.Width.Value * 1.75)
                    return true;
                return dimension is "square" && item.Orientation.Equals("square", StringComparison.OrdinalIgnoreCase);
            });
        }

        private bool MatchesTags(AssetSmartFilterItem item)
        {
            return _tags.Count == 0 ||
                   _tags.Any(tag => item.Tags.Any(itemTag => Contains(itemTag, tag)));
        }

        private bool MatchesRating(AssetSmartFilterItem item)
        {
            return _ratings.Count == 0 ||
                   _ratings.Any(rating => rating.Matches(item.Rating));
        }

        private static bool MatchesAny(IReadOnlyList<string> filters, params string[] values)
        {
            return filters.Count == 0 ||
                   filters.Any(filter => values.Any(value => Contains(value, filter)));
        }

        private static bool MatchesContains(IReadOnlyList<string> filters, params string?[] values)
        {
            return filters.Count == 0 ||
                   filters.Any(filter => values.Any(value => value is not null && Contains(value, filter)));
        }

        private static bool Contains(string value, string filter)
            => value.Contains(filter, StringComparison.OrdinalIgnoreCase);

        private static IEnumerable<string> SplitTerms(string query)
            => (query ?? "")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        private static string NormalizeDateAlias(string value) => value switch
        {
            "recent" or "7d" or "7days" or "last7" => "week",
            "30d" or "30days" or "last30" => "month",
            "thisyear" => "year",
            _ => value
        };

        private static bool? ParseBool(string value) => value switch
        {
            "yes" or "true" or "1" or "on" or "duplicate" or "duplicates" => true,
            "no" or "false" or "0" or "off" or "unique" => false,
            _ => null
        };

        private static void AddFilter(List<string> filters, string label, IReadOnlyList<string> values)
        {
            if (values.Count == 0)
                return;

            filters.Add($"{label}:{string.Join("/", values)}");
        }
    }

    private sealed record RatingFilter(int? Exact, int? Minimum, bool Unrated)
    {
        public bool Matches(int? rating)
        {
            if (Unrated)
                return rating is null;
            if (rating is null)
                return false;
            if (Minimum is not null)
                return rating.Value >= Minimum.Value;
            return Exact is null || rating.Value == Exact.Value;
        }

        public static RatingFilter Parse(string value)
        {
            if (value is "none" or "unrated")
                return new RatingFilter(null, null, true);

            if (value.StartsWith(">=", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(value[2..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minimum))
            {
                return new RatingFilter(null, Math.Clamp(minimum, -1, 5), false);
            }

            if (value.EndsWith('+') &&
                int.TryParse(value[..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out minimum))
            {
                return new RatingFilter(null, Math.Clamp(minimum, -1, 5), false);
            }

            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var exact)
                ? new RatingFilter(Math.Clamp(exact, -1, 5), null, false)
                : new RatingFilter(null, null, false);
        }
    }
}
