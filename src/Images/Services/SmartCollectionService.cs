using System.IO;
using System.Text.Json;
using Images.Localization;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public sealed record SmartCollectionDefinition(
    string Name,
    SmartCollectionCriteria Criteria)
{
    public string SummaryText => Criteria.ToSummary();
}

public sealed record SmartCollectionCriteria(
    IReadOnlyList<string>? FolderRoots = null,
    int? MinRating = null,
    int? MaxRating = null,
    IReadOnlyList<string>? RequiredTags = null,
    IReadOnlyList<string>? RequiredFormats = null,
    string? Orientation = null,
    string? DimensionBucket = null,
    string? DateBucket = null,
    bool? DuplicatesOnly = null,
    string? Camera = null,
    string? Lens = null,
    int? MinIso = null,
    int? MaxIso = null,
    SmartCollectionMapArea? MapArea = null,
    string? ColorLabel = null,
    int? MinFaces = null,
    int? MaxFaces = null,
    string? ContentKind = null,
    bool? NoTags = null,
    bool? NoLocation = null,
    bool? NoCaptureDate = null,
    bool? OnThisDay = null)
{
    public bool IsEmpty =>
        (FolderRoots is null || FolderRoots.Count == 0) &&
        MinRating is null && MaxRating is null &&
        (RequiredTags is null || RequiredTags.Count == 0) &&
        (RequiredFormats is null || RequiredFormats.Count == 0) &&
        Orientation is null && DimensionBucket is null && DateBucket is null &&
        DuplicatesOnly is null &&
        string.IsNullOrWhiteSpace(Camera) && string.IsNullOrWhiteSpace(Lens) &&
        MinIso is null && MaxIso is null && MapArea is null &&
        string.IsNullOrWhiteSpace(ColorLabel) && MinFaces is null && MaxFaces is null &&
        string.IsNullOrWhiteSpace(ContentKind) &&
        NoTags is null && NoLocation is null && NoCaptureDate is null && OnThisDay is null;

    public string ToSummary()
    {
        var parts = new List<string>();
        if (FolderRoots is { Count: > 0 })
            parts.Add(Strings.FormatPlural("SmartCollectionFolderCountFormat", FolderRoots.Count, FolderRoots.Count));
        if (MinRating is not null || MaxRating is not null)
            parts.Add(Strings.Format(nameof(Strings.SmartCollectionRatingRangeFormat), MinRating ?? 0, MaxRating ?? 5));
        if (RequiredTags is { Count: > 0 })
            parts.Add(Strings.FormatPlural("SmartCollectionTagCountFormat", RequiredTags.Count, RequiredTags.Count));
        if (RequiredFormats is { Count: > 0 }) parts.Add(string.Join("/", RequiredFormats));
        if (Orientation is not null) parts.Add(Orientation);
        if (DimensionBucket is not null) parts.Add(DimensionBucket);
        if (DateBucket is not null) parts.Add(DateBucket);
        if (DuplicatesOnly == true) parts.Add(Strings.SmartCollectionDuplicates);
        if (!string.IsNullOrWhiteSpace(Camera)) parts.Add(Camera);
        if (!string.IsNullOrWhiteSpace(Lens)) parts.Add(Lens);
        if (MinIso is not null || MaxIso is not null)
            parts.Add(MaxIso is null
                ? Strings.Format(nameof(Strings.SmartCollectionMinimumIsoFormat), MinIso)
                : Strings.Format(nameof(Strings.SmartCollectionIsoRangeFormat), MinIso ?? 0, MaxIso));
        if (MapArea is not null) parts.Add(Strings.SmartCollectionMapArea);
        if (!string.IsNullOrWhiteSpace(ColorLabel)) parts.Add(ColorLabel);
        if (MinFaces is not null || MaxFaces is not null)
            parts.Add(MaxFaces is null
                ? Strings.FormatPlural("SmartCollectionMinimumFacesFormat", MinFaces.GetValueOrDefault(), MinFaces)
                : Strings.Format(nameof(Strings.SmartCollectionFaceRangeFormat), MinFaces ?? 0, MaxFaces));
        if (!string.IsNullOrWhiteSpace(ContentKind)) parts.Add(ContentKinds.Label(ContentKind));
        if (NoTags == true) parts.Add(Strings.SmartCollectionNoKeywords);
        if (NoLocation == true) parts.Add(Strings.SmartCollectionNoLocation);
        if (NoCaptureDate == true) parts.Add(Strings.SmartCollectionNoCaptureDate);
        if (OnThisDay == true) parts.Add(Strings.SmartCollectionOnThisDaySummary);
        return parts.Count == 0 ? Strings.SmartCollectionAllImages : string.Join(", ", parts);
    }

    public bool Matches(AssetSmartFilterItem item)
    {
        if (FolderRoots is { Count: > 0 } &&
            !FolderRoots.Any(root =>
                string.Equals(item.Folder, root, StringComparison.OrdinalIgnoreCase) ||
                item.Folder.StartsWith(
                    root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase)))
            return false;

        if (MinRating is not null && (item.Rating ?? 0) < MinRating.Value) return false;
        if (MaxRating is not null && (item.Rating ?? 0) > MaxRating.Value) return false;

        if (RequiredTags is { Count: > 0 } &&
            !RequiredTags.All(tag => item.Tags.Any(t => t.Contains(tag, StringComparison.OrdinalIgnoreCase))))
            return false;

        if (RequiredFormats is { Count: > 0 } &&
            !RequiredFormats.Any(f => f.Equals(item.Format, StringComparison.OrdinalIgnoreCase) ||
                                     f.Equals(item.Extension, StringComparison.OrdinalIgnoreCase)))
            return false;

        if (Orientation is not null &&
            !Orientation.Equals(item.Orientation, StringComparison.OrdinalIgnoreCase))
            return false;

        if (DimensionBucket is not null &&
            !DimensionBucket.Equals(item.DimensionBucket, StringComparison.OrdinalIgnoreCase))
            return false;

        if (DateBucket is not null &&
            !DateBucket.Equals(item.DateBucket, StringComparison.OrdinalIgnoreCase))
            return false;

        if (DuplicatesOnly == true && !item.IsDuplicate) return false;

        if (!string.IsNullOrWhiteSpace(Camera) &&
            !$"{item.CameraMake} {item.CameraModel}".Contains(Camera.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrWhiteSpace(Lens) &&
            !(item.LensModel ?? "").Contains(Lens.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;

        if ((MinIso is not null || MaxIso is not null) &&
            (item.Iso is not { } iso || iso < (MinIso ?? 0) || iso > (MaxIso ?? int.MaxValue)))
            return false;

        if (MapArea is not null &&
            (item.Latitude is not { } latitude || item.Longitude is not { } longitude || !MapArea.Contains(latitude, longitude)))
            return false;

        if (!string.IsNullOrWhiteSpace(ColorLabel) &&
            !ColorLabel.Trim().Equals(item.ColorLabel, StringComparison.OrdinalIgnoreCase))
            return false;

        if (MinFaces is not null && item.FaceCount < MinFaces.Value) return false;
        if (MaxFaces is not null && item.FaceCount > MaxFaces.Value) return false;

        if (!string.IsNullOrWhiteSpace(ContentKind) &&
            !ContentKind.Equals(item.ContentKind, StringComparison.OrdinalIgnoreCase))
            return false;

        if (NoTags == true && !item.LacksTags) return false;
        if (NoLocation == true && !item.LacksLocation) return false;
        if (NoCaptureDate == true && !item.LacksCaptureDate) return false;
        if (OnThisDay == true && (item.CapturedUtc is not { } captured || !IsOnThisDay(captured, DateTime.Today))) return false;

        return true;
    }

    /// <summary>
    /// V140-192: taken on today's month and day in an earlier year, by the capture date rule of
    /// V140-154. A February 29 photo shows on February 28 when this year has no 29th.
    /// </summary>
    public static bool IsOnThisDay(DateTimeOffset capturedUtc, DateTime today)
    {
        var taken = capturedUtc.ToLocalTime();
        if (taken.Year >= today.Year)
            return false;
        if (taken.Month != today.Month)
            return false;
        return taken.Day == today.Day ||
               (taken.Day == 29 && taken.Month == 2 && today.Day == 28 && !DateTime.IsLeapYear(today.Year));
    }
}

/// <summary>A map rectangle in decimal degrees. West above East means it crosses the date line.</summary>
public sealed record SmartCollectionMapArea(double South, double West, double North, double East)
{
    public bool Contains(double latitude, double longitude)
    {
        if (latitude < South || latitude > North)
            return false;

        return West <= East
            ? longitude >= West && longitude <= East
            : longitude >= West || longitude <= East;
    }
}

public sealed record SmartCollectionStore(
    IReadOnlyList<SmartCollectionDefinition> Collections);

/// <param name="SearchedCount">How many photos the rules were tried on.</param>
/// <param name="UnreadFolders">Folders from the rules that are gone or could not be read.</param>
public sealed record SmartCollectionMatches(
    IReadOnlyList<string> Paths,
    int SearchedCount,
    IReadOnlyList<string> UnreadFolders);

public sealed class SmartCollectionService
{
    private static readonly ILogger _log = Log.Get(nameof(SmartCollectionService));
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General)
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string? _storagePath;
    private List<SmartCollectionDefinition> _collections = [];
    private bool _storeIsUnread;

    public SmartCollectionService(string? storagePath = null)
    {
        _storagePath = storagePath ?? DefaultPath();
        Load();
    }

    public IReadOnlyList<SmartCollectionDefinition> Collections => _collections;

    /// <summary>
    /// Screenshots, Receipts and Documents (V40-41) and On this day (V140-192): always listed,
    /// never stored or edited.
    /// </summary>
    public IReadOnlyList<SmartCollectionDefinition> BuiltInCollections { get; } =
    [
        .. ContentKindClassifier.BuiltInCollections(),
        new(Strings.SmartCollectionOnThisDay, new SmartCollectionCriteria(OnThisDay: true))
    ];

    /// <summary>The catalog's sorted kinds; read only when a collection asks for a kind.</summary>
    internal Func<IReadOnlyDictionary<string, CatalogContentKindState>> ContentKindSource { get; init; } = ReadCatalogContentKinds;

    public bool IsBuiltIn(string name)
        => BuiltInCollections.Any(collection => collection.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyDictionary<string, CatalogContentKindState> ReadCatalogContentKinds()
    {
        var path = CatalogService.DefaultCatalogPath;
        return path is not null && File.Exists(path)
            ? new CatalogService(path).GetContentKindStates()
            : new Dictionary<string, CatalogContentKindState>();
    }

    /// <summary>True when the last change could not be written, so only this instance knows about it.</summary>
    public bool SaveFailed { get; private set; }

    public bool Add(string name, SmartCollectionCriteria criteria)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (_collections.Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return false;

        _collections.Add(new SmartCollectionDefinition(name.Trim(), criteria));
        Save();
        return true;
    }

    public bool Remove(string name)
    {
        var index = _collections.FindIndex(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return false;
        _collections.RemoveAt(index);
        Save();
        return true;
    }

    public bool Rename(string oldName, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName)) return false;
        var index = _collections.FindIndex(c => c.Name.Equals(oldName, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return false;
        if (_collections.Any(c => c.Name.Equals(newName, StringComparison.OrdinalIgnoreCase)))
            return false;

        _collections[index] = _collections[index] with { Name = newName.Trim() };
        Save();
        return true;
    }

    /// <summary>Renames a collection and replaces its rules in one write.</summary>
    public bool Update(string name, string newName, SmartCollectionCriteria criteria)
    {
        var trimmed = newName?.Trim() ?? "";
        var index = _collections.FindIndex(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        var taken = _collections.FindIndex(c => c.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
        if (trimmed.Length == 0 || index < 0 || (taken >= 0 && taken != index)) return false;

        _collections[index] = new SmartCollectionDefinition(trimmed, criteria);
        Save();
        return true;
    }

    public void MoveUp(int index)
    {
        if (index <= 0 || index >= _collections.Count) return;
        (_collections[index - 1], _collections[index]) = (_collections[index], _collections[index - 1]);
        Save();
    }

    public void MoveDown(int index)
    {
        if (index < 0 || index >= _collections.Count - 1) return;
        (_collections[index], _collections[index + 1]) = (_collections[index + 1], _collections[index]);
        Save();
    }

    public IReadOnlyList<AssetSmartFilterItem> Apply(
        string name,
        IReadOnlyList<AssetSmartFilterItem> items)
    {
        var definition = _collections.FirstOrDefault(
            c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (definition is null) return items;

        return items.Where(item => definition.Criteria.Matches(item)).ToList();
    }

    /// <summary>
    /// Searches the folders and everything below them for photos that match the collection's rules.
    /// Reads every photo it finds, so call it off the UI thread.
    /// </summary>
    public SmartCollectionMatches Find(
        string name,
        IReadOnlyList<string> folders,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var definition = _collections.Concat(BuiltInCollections)
            .FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (definition is null) return new SmartCollectionMatches([], 0, []);

        var sources = WorkflowSourceCollector.Collect(folders);
        var index = AssetSmartFilterService.BuildIndex(
            sources.Files,
            readPalette: false,
            findDuplicates: definition.Criteria.DuplicatesOnly == true,
            progress: progress,
            cancellationToken: cancellationToken,
            contentKinds: string.IsNullOrWhiteSpace(definition.Criteria.ContentKind) ? null : ContentKindSource());
        var matches = index.Where(definition.Criteria.Matches);
        // A year's photos together, the latest year first, each year in the order they were taken.
        if (definition.Criteria.OnThisDay == true)
            matches = matches
                .OrderByDescending(item => item.CapturedUtc!.Value.ToLocalTime().Year)
                .ThenBy(item => item.CapturedUtc!.Value);
        return new SmartCollectionMatches(
            matches.Select(item => item.Path).ToList(),
            sources.Files.Count,
            sources.SkippedSources);
    }

    private void Load()
    {
        if (_storagePath is null || !File.Exists(_storagePath))
        {
            _collections = [];
            return;
        }

        try
        {
            var json = BoundedTextFileReader.ReadUtf8(
                _storagePath,
                BoundedTextFileReader.MaxServiceStateBytes,
                Strings.SmartCollectionStoreLabel);
            var store = JsonSerializer.Deserialize<SmartCollectionStore>(json, JsonOptions);
            _collections = store?.Collections?
                .Where(collection => collection is { Name: not null, Criteria: not null })
                .ToList() ?? [];
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not load smart collections from {Path}", _storagePath);
            _collections = [];
            _storeIsUnread = true;
        }
    }

    private void Save()
    {
        if (_storagePath is null) return;

        try
        {
            var dir = Path.GetDirectoryName(_storagePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            // The file holds collections that could not be read. Put it aside before writing new ones.
            if (_storeIsUnread && File.Exists(_storagePath))
                File.Move(_storagePath, $"{_storagePath}.corrupt-{DateTime.Now:yyyyMMdd-HHmmssfff}");
            _storeIsUnread = false;

            var store = new SmartCollectionStore(_collections);
            var json = JsonSerializer.Serialize(store, JsonOptions);
            var tempPath = CreateTempPath(_storagePath);
            try
            {
                File.WriteAllText(tempPath, json, System.Text.Encoding.UTF8);
                File.Move(tempPath, _storagePath, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                    // Stale temp files are harmless; the next save uses a fresh GUID name.
                }
            }

            SaveFailed = false;
        }
        catch (Exception ex)
        {
            SaveFailed = true;
            _log.LogWarning(ex, "Could not save smart collections to {Path}", _storagePath);
        }
    }

    private static string CreateTempPath(string storagePath)
    {
        var directory = Path.GetDirectoryName(storagePath);
        return Path.Combine(
            string.IsNullOrEmpty(directory) ? "." : directory,
            $"{Path.GetFileName(storagePath)}.{Guid.NewGuid():N}.tmp");
    }

    private static string? DefaultPath()
    {
        var dir = AppStorage.TryGetAppDirectory();
        return dir is null ? null : Path.Combine(dir, "smart-collections.json");
    }
}
