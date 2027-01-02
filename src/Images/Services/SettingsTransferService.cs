using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Images.Localization;

namespace Images.Services;

public sealed class SettingsTransferService
{
    public const int CurrentFormatVersion = 1;
    public const int MaxTransferBytes = BoundedTextFileReader.MaxWorkflowImportBytes;
    internal const int MaxSettings = 64;
    internal const int MaxHotkeys = 128;

    private const string FormatId = "images-settings";

    private static readonly IReadOnlyDictionary<string, Func<string, bool>> PortableSettings =
        new ReadOnlyDictionary<string, Func<string, bool>>(
            new Dictionary<string, Func<string, bool>>(StringComparer.Ordinal)
            {
                [Keys.RememberWindowPlacement] = IsBool,
                [Keys.FilmstripVisible] = IsBool,
                [Keys.HideTitleBar] = IsBool,
                [Keys.MetadataHudVisible] = IsBool,
                [Keys.ZoomLock] = IsBool,
                [Keys.TransparencyGrid] = IsBool,
                [Keys.FocusPeaking] = IsBool,
                [Keys.ExposureClipping] = IsBool,
                [Keys.LoupeFactor] = IsLoupeFactor,
                [Keys.RestoreLastSession] = IsBool,
                [Keys.FollowExplorerSort] = IsBool,
                [Keys.ReuseWindow] = IsBool,
                [Keys.WheelNavigation] = IsBool,
                [Keys.DontEnlargeSmallPictures] = IsBool,
                [Keys.PhotoTextIndex] = IsBool,
                [Keys.ColorManagement] = IsBool,
                [Keys.HdrToneMapOperator] = IsEnumName<ToneMapOperator>,
                [Keys.StopAtEnds] = IsBool,
                [Keys.ConfirmRecycleBinDelete] = IsBool,
                [Keys.AccessibilityReduceMotion] = IsBool,
                [Keys.AccessibilityHighContrast] = IsBool,
                [Keys.ArchiveRightToLeft] = IsBool,
                [Keys.ArchiveOldScanFilter] = IsBool,
                [Keys.ArchiveSpreadMode] = IsBool,
                [Keys.ArchiveContinuousMode] = IsBool,
                [Keys.Locale] = value => string.IsNullOrEmpty(value) || value.Equals("en", StringComparison.OrdinalIgnoreCase),
                [Keys.ViewerSortMode] = IsEnumName<DirectorySortMode>,
                [Keys.SiblingFolderAutoSwitch] = IsBool,
                [Keys.PairRawAndJpeg] = IsBool,
                [Keys.GalleryTileSize] = IsGalleryTileSize,
                [Keys.GalleryShowMarks] = IsBool,
                [Keys.GalleryStackBursts] = IsBool,
                [Keys.WritebackBackupPolicy] = value => IsOneOf(value, "none", "same-folder", "app-local"),
                [Keys.WritebackConfirmFirst] = IsBool,
                [Keys.KeepModifiedDate] = IsBool,
                [Keys.WritebackBackupCapMb] = value => IsOneOf(value, "500", "2048", "10240"),
                [Keys.ThemeMode] = value => IsOneOf(value, "dark", "latte", "system", "high-contrast"),
                [Keys.DuplicateKeepRules] = value => DuplicateKeepRules.Serialize(DuplicateKeepRules.Parse(value)) == value,
                [Keys.SemanticSearchMaxCandidates] = value => SemanticSearchService.MaxSearchCandidateChoices
                    .Any(choice => choice.ToString(CultureInfo.InvariantCulture) == value),
                [Keys.SemanticSearchModel] = value => IsOneOf(value, SemanticSearchService.ClipModelChoice, SemanticSearchService.SigLipModelChoice)
            });

    private readonly SettingsService _settings;
    private readonly CommandShortcutService _shortcuts;

    public SettingsTransferService(SettingsService settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _shortcuts = new CommandShortcutService(settings);
    }

    public SettingsTransferExportResult Export(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var definition in PortableSettings.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            var value = _settings.GetString(definition.Key);
            if (value is null)
                continue;
            if (!IsBoundedText(definition.Key, 128) || !IsBoundedText(value, 256) || !definition.Value(value))
                throw new InvalidDataException(Strings.Format(nameof(Strings.SettingsTransferInvalidValueFormat), definition.Key));
            settings.Add(definition.Key, value);
        }

        var knownActions = _shortcuts.Definitions
            .Select(item => item.Id)
            .ToHashSet(StringComparer.Ordinal);
        var portableHotkeys = _settings.GetHotkeys()
            .Where(item => knownActions.Contains(item.Action))
            .Where(item => ShortcutGesture.TryCreate(item.Key, item.Modifiers, out _))
            .OrderBy(item => item.Action, StringComparer.Ordinal)
            .ToList();
        if (!_shortcuts.TryValidateOverrides(portableHotkeys, out var hotkeyError))
            throw new InvalidDataException(hotkeyError ?? Strings.SettingsTransferHotkeysNotPortable);

        var hotkeys = portableHotkeys
            .Select(item => new SettingsTransferHotkey(item.Action, item.Key, item.Modifiers))
            .ToList();

        var document = new SettingsTransferDocument(FormatId, CurrentFormatVersion, settings, hotkeys);
        var json = JsonSerializer.Serialize(document, SettingsTransferJsonContext.Default.SettingsTransferDocument);
        if (Encoding.UTF8.GetByteCount(json) > MaxTransferBytes)
            throw new InvalidDataException(Strings.SettingsTransferExportTooLarge);

        WriteAtomically(path, json);
        return new SettingsTransferExportResult(settings.Count, hotkeys.Count);
    }

    public SettingsTransferPreview PreviewImport(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var json = BoundedTextFileReader.ReadUtf8(path, MaxTransferBytes, Strings.SettingsTransferLabel);

        using (var parsed = JsonDocument.Parse(json, new JsonDocumentOptions
               {
                   AllowTrailingCommas = false,
                   CommentHandling = JsonCommentHandling.Disallow,
                   MaxDepth = 16
               }))
        {
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(Strings.SettingsTransferRootNotObject);
            EnsureNoDuplicateProperties(parsed.RootElement);
        }

        SettingsTransferDocument document;
        try
        {
            document = JsonSerializer.Deserialize(json, SettingsTransferJsonContext.Default.SettingsTransferDocument)
                       ?? throw new InvalidDataException(Strings.SettingsTransferEmpty);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(Strings.SettingsTransferMalformedJson, ex);
        }

        if (!string.Equals(document.Format, FormatId, StringComparison.Ordinal))
            throw new InvalidDataException(Strings.SettingsTransferWrongFile);
        if (document.Version != CurrentFormatVersion)
            throw new InvalidDataException(Strings.Format(nameof(Strings.SettingsTransferUnsupportedVersionFormat), document.Version));
        if (document.Settings is null || document.Hotkeys is null)
            throw new InvalidDataException(Strings.SettingsTransferMissingCollections);
        if (document.Settings.Count > MaxSettings || document.Hotkeys.Count > MaxHotkeys)
            throw new InvalidDataException(Strings.SettingsTransferTooManyEntries);

        var portable = new Dictionary<string, string>(StringComparer.Ordinal);
        var ignoredSettings = 0;
        foreach (var item in document.Settings)
        {
            if (!IsBoundedText(item.Key, 128) || !IsBoundedText(item.Value, 256))
                throw new InvalidDataException(Strings.SettingsTransferOversizedSetting);

            if (!PortableSettings.TryGetValue(item.Key, out var validator))
            {
                ignoredSettings++;
                continue;
            }

            if (!validator(item.Value))
                throw new InvalidDataException(Strings.Format(nameof(Strings.SettingsTransferInvalidValueFormat), item.Key));
            portable.Add(item.Key, item.Value);
        }

        var knownActions = _shortcuts.Definitions
            .Select(item => item.Id)
            .ToHashSet(StringComparer.Ordinal);
        var seenActions = new HashSet<string>(StringComparer.Ordinal);
        var hotkeys = new List<HotkeyOverride>();
        var ignoredHotkeys = 0;
        foreach (var item in document.Hotkeys)
        {
            if (!IsBoundedText(item.Action, 128) ||
                !IsBoundedText(item.Key, 64) ||
                item.Modifiers is null || item.Modifiers.Length > 64)
            {
                throw new InvalidDataException(Strings.SettingsTransferOversizedHotkey);
            }

            if (!seenActions.Add(item.Action))
                throw new InvalidDataException(Strings.Format(nameof(Strings.SettingsTransferRepeatedHotkeyFormat), item.Action));
            if (!knownActions.Contains(item.Action))
            {
                ignoredHotkeys++;
                continue;
            }

            hotkeys.Add(new HotkeyOverride(item.Action, item.Key, item.Modifiers));
        }

        if (!_shortcuts.TryValidateOverrides(hotkeys, out var hotkeyError))
            throw new InvalidDataException(hotkeyError ?? Strings.SettingsTransferInvalidHotkeys);

        return new SettingsTransferPreview(
            CurrentFormatVersion,
            new ReadOnlyDictionary<string, string>(portable),
            hotkeys.AsReadOnly(),
            ignoredSettings,
            ignoredHotkeys)
        {
            WeakenedSafetySettings = FindWeakenedSafetySettings(portable),
        };
    }

    // The settings that protect originals. A file from someone else that switches one off is named
    // in the status beside Undo, not folded into a count.
    private IReadOnlyList<string> FindWeakenedSafetySettings(IReadOnlyDictionary<string, string> imported)
    {
        var weakened = new List<string>();
        if (imported.TryGetValue(Keys.WritebackBackupPolicy, out var policy) &&
            string.Equals(policy, "none", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(_settings.GetString(Keys.WritebackBackupPolicy, "app-local"), "none", StringComparison.OrdinalIgnoreCase))
            weakened.Add(Keys.WritebackBackupPolicy);
        if (imported.TryGetValue(Keys.WritebackConfirmFirst, out var confirm) &&
            bool.TryParse(confirm, out var confirmFirst) && !confirmFirst &&
            _settings.GetBool(Keys.WritebackConfirmFirst, true))
            weakened.Add(Keys.WritebackConfirmFirst);
        return weakened.AsReadOnly();
    }

    public void ApplyImport(SettingsTransferPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (preview.Version != CurrentFormatVersion || preview.Settings.Count > MaxSettings || preview.Hotkeys.Count > MaxHotkeys)
            throw new InvalidDataException(Strings.SettingsTransferInvalidPreview);

        foreach (var item in preview.Settings)
        {
            if (!PortableSettings.TryGetValue(item.Key, out var validator) || !validator(item.Value))
                throw new InvalidDataException(Strings.Format(nameof(Strings.SettingsTransferInvalidValueFormat), item.Key));
        }
        if (!_shortcuts.TryValidateOverrides(preview.Hotkeys, out var hotkeyError))
            throw new InvalidDataException(hotkeyError ?? Strings.SettingsTransferInvalidHotkeys);

        _settings.ApplyPortableSettings(preview.Settings, preview.Hotkeys);
    }

    /// <summary>The values <paramref name="preview"/> would replace, for <see cref="RestoreSnapshot"/>.</summary>
    public SettingsTransferSnapshot CaptureBeforeImport(SettingsTransferPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var settings = preview.Settings.Keys.ToDictionary(key => key, key => _settings.GetString(key), StringComparer.Ordinal);
        var hotkeys = preview.Hotkeys
            .Select(hotkey => hotkey.Action)
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(action => action, action => _settings.GetHotkey(action), StringComparer.Ordinal);
        return new SettingsTransferSnapshot(settings, hotkeys);
    }

    public void RestoreSnapshot(SettingsTransferSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _settings.RestorePortableSettings(snapshot.Settings, snapshot.Hotkeys);
    }

    internal static bool IsPortableSetting(string key) => PortableSettings.ContainsKey(key);

    private static void EnsureNoDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new InvalidDataException(Strings.Format(nameof(Strings.SettingsTransferRepeatedPropertyFormat), property.Name));
                EnsureNoDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                EnsureNoDuplicateProperties(item);
        }
    }

    private static void WriteAtomically(string path, string json)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(directory))
            throw new InvalidDataException(Strings.SettingsTransferInvalidDestination);
        Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tempPath, json, new UTF8Encoding(false));
            File.Move(tempPath, fullPath, overwrite: true);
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
                // Best-effort cleanup after a failed export.
            }
        }
    }

    private static bool IsBool(string value) => bool.TryParse(value, out _);

    // By name only: Enum.TryParse also takes any number, defined or not, such as "999".
    private static bool IsEnumName<TEnum>(string value) where TEnum : struct, Enum
        => Enum.GetNames<TEnum>().Contains(value, StringComparer.OrdinalIgnoreCase);

    private static bool IsLoupeFactor(string value)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var factor) &&
           factor is 2 or 3 or 4 or 6;

    private static bool IsGalleryTileSize(string value)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var size) &&
           double.IsFinite(size) && size is >= 80 and <= 320;

    private static bool IsOneOf(string value, params string[] choices)
        => choices.Contains(value, StringComparer.OrdinalIgnoreCase);

    private static bool IsBoundedText(string? value, int maxLength)
        => value is not null && value.Length <= maxLength && !value.Any(char.IsControl);
}

public sealed record SettingsTransferExportResult(int SettingsCount, int HotkeyCount);

/// <summary>Settings and shortcuts as they were before an import. Null means there was none.</summary>
public sealed record SettingsTransferSnapshot(
    IReadOnlyDictionary<string, string?> Settings,
    IReadOnlyDictionary<string, HotkeyOverride?> Hotkeys);

public sealed class SettingsTransferPreview
{
    internal SettingsTransferPreview(
        int version,
        IReadOnlyDictionary<string, string> settings,
        IReadOnlyList<HotkeyOverride> hotkeys,
        int ignoredSettingsCount,
        int ignoredHotkeysCount)
    {
        Version = version;
        Settings = settings;
        Hotkeys = hotkeys;
        IgnoredSettingsCount = ignoredSettingsCount;
        IgnoredHotkeysCount = ignoredHotkeysCount;
    }

    public int Version { get; }
    public IReadOnlyDictionary<string, string> Settings { get; }
    public IReadOnlyList<HotkeyOverride> Hotkeys { get; }
    public int IgnoredSettingsCount { get; }
    public int IgnoredHotkeysCount { get; }
    public int IgnoredCount => IgnoredSettingsCount + IgnoredHotkeysCount;

    /// <summary>Keys of the safety settings this import switches off compared with now.</summary>
    public IReadOnlyList<string> WeakenedSafetySettings { get; init; } = [];
}

internal sealed record SettingsTransferDocument(
    string Format,
    int Version,
    Dictionary<string, string>? Settings,
    List<SettingsTransferHotkey>? Hotkeys);

internal sealed record SettingsTransferHotkey(string Action, string Key, string Modifiers);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
[JsonSerializable(typeof(SettingsTransferDocument))]
internal partial class SettingsTransferJsonContext : JsonSerializerContext;
