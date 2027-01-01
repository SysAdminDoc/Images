using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// Saved creator, copyright and contact details, the way Bridge keeps metadata templates. Empty
/// fields are not part of the template and are never written.
/// </summary>
/// <param name="ReplaceExisting">False keeps a value a photo already has; true writes over it.</param>
public sealed record MetadataTemplate(string Name, IReadOnlyDictionary<MetadataField, string> Fields, bool ReplaceExisting = false)
{
    public override string ToString() => Name;
}

/// <summary>Stores templates in the app's data folder, in the same JSON shape as the keyword sets.</summary>
public sealed class MetadataTemplateService
{
    private const int MaxTemplateCount = 100;
    private const int MaxNameLength = 100;
    private const int MaxValueLength = 2000;
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(MetadataTemplateService));
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General)
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record Store(IReadOnlyList<MetadataTemplate> Templates);

    private readonly string? _storagePath;
    private readonly Func<DateTime> _now;
    private List<MetadataTemplate> _templates = [];
    private bool _storeUnreadable;

    public MetadataTemplateService(string? storagePath = null, Func<DateTime>? now = null)
    {
        _storagePath = storagePath ?? DefaultPath();
        _now = now ?? (() => DateTime.Now);
        Load();
    }

    public IReadOnlyList<MetadataTemplate> Templates => _templates;

    /// <summary>True when the last save or delete stayed in memory only, because the file couldn't be written.</summary>
    public bool LastSaveFailed { get; private set; }

    /// <summary>The fields a template can hold, in the order the editor shows them.</summary>
    public static IReadOnlyList<MetadataField> TemplateFields { get; } = MetadataFields.All.Where(info => info.InTemplate).Select(info => info.Field).ToList();

    /// <summary>Adds the template, or replaces the one with the same name. Returns the stored copy, or null when it can't be kept.</summary>
    public MetadataTemplate? Save(MetadataTemplate template)
    {
        if (Normalize(template) is not { } normalized)
            return null;

        var index = _templates.FindIndex(existing => existing.Name.Equals(normalized.Name, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
            _templates[index] = normalized;
        else if (_templates.Count < MaxTemplateCount)
            _templates.Add(normalized);
        else
            return null;

        Persist();
        return normalized;
    }

    public bool Remove(string name)
    {
        if (_templates.RemoveAll(template => template.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) == 0)
            return false;

        Persist();
        return true;
    }

    /// <summary>Writes the template to every file, as one Undo step.</summary>
    public static MetadataBatchResult Apply(
        MetadataTemplate template,
        IEnumerable<string> paths,
        MetadataWriteService writer,
        CancellationToken cancellationToken = default)
        => writer.Apply(
            paths,
            template.Fields,
            template.ReplaceExisting,
            Images.Localization.Strings.Format(nameof(Images.Localization.Strings.MetadataTemplateRecoveryTitleFormat), template.Name),
            cancellationToken);

    internal static MetadataTemplate? Normalize(MetadataTemplate? template)
    {
        // A hand-edited or damaged store can hold a null entry or one with no fields.
        if (template?.Fields is null)
            return null;

        var name = template.Name?.Trim() ?? "";
        if (name.Length is 0 or > MaxNameLength)
            return null;

        var fields = template.Fields
            .Where(field => TemplateFields.Contains(field.Key))
            .Select(field => (field.Key, Value: MetadataFields.Normalize(field.Key, field.Value)))
            .Where(field => field.Value.Length is > 0 and <= MaxValueLength)
            .OrderBy(field => field.Key)
            .ToDictionary(field => field.Key, field => field.Value);
        return fields.Count == 0 ? null : new MetadataTemplate(name, fields, template.ReplaceExisting);
    }

    private void Load()
    {
        if (_storagePath is null || !File.Exists(_storagePath))
            return;

        try
        {
            var json = BoundedTextFileReader.ReadUtf8(_storagePath, BoundedTextFileReader.MaxServiceStateBytes, Strings.MetadataTemplateStoreLabel);
            _templates = (JsonSerializer.Deserialize<Store>(json, JsonOptions)?.Templates ?? [])
                .Select(Normalize)
                .OfType<MetadataTemplate>()
                .DistinctBy(template => template.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxTemplateCount)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
        {
            Log.LogWarning(ex, "Failed to load metadata templates from {Path}", _storagePath);
            _templates = [];
            _storeUnreadable = true;
        }
    }

    private void Persist()
    {
        if (_storagePath is null)
            return;

        try
        {
            if (Path.GetDirectoryName(_storagePath) is { Length: > 0 } folder)
                Directory.CreateDirectory(folder);

            // A store that couldn't be read is kept under a dated name before anything replaces
            // it. If it can't be moved aside either, nothing is written over it.
            if (_storeUnreadable && File.Exists(_storagePath))
                File.Move(_storagePath, KeptPath(_storagePath, _now()));
            _storeUnreadable = false;

            var temporaryPath = _storagePath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(new Store(_templates), JsonOptions), new System.Text.UTF8Encoding(false));
            File.Move(temporaryPath, _storagePath, overwrite: true);
            LastSaveFailed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.LogWarning(ex, "Failed to save metadata templates to {Path}", _storagePath);
            LastSaveFailed = true;
        }
    }

    internal static string KeptPath(string storagePath, DateTime now)
        => Path.Combine(
            Path.GetDirectoryName(storagePath) ?? "",
            $"{Path.GetFileNameWithoutExtension(storagePath)}.unreadable-{now:yyyyMMdd-HHmmss}{Path.GetExtension(storagePath)}");

    private static string? DefaultPath()
        => AppStorage.TryGetAppDirectory() is { } folder ? Path.Combine(folder, "metadata-templates.json") : null;
}
