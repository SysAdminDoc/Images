using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public sealed record KeywordSetDefinition(
    string Name,
    IReadOnlyList<string> Keywords)
{
    public string KeywordsText => string.Join(", ", Keywords);

    public override string ToString() => Name;
}

public sealed record KeywordSetCollection(
    IReadOnlyList<KeywordSetDefinition> Sets);

public sealed class KeywordSetService
{
    private const int MaxSetCount = 100;
    private const int MaxKeywordsPerSet = 256;
    private static readonly ILogger _log = Log.Get(nameof(KeywordSetService));
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General)
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string? _storagePath;
    private List<KeywordSetDefinition> _sets = [];

    public KeywordSetService(string? storagePath = null)
    {
        _storagePath = storagePath ?? DefaultPath();
        Load();
    }

    public IReadOnlyList<KeywordSetDefinition> Sets => _sets;

    public bool Add(string name, IEnumerable<string> keywords)
    {
        if (!TryCreateDefinition(name, keywords, out var definition)) return false;
        if (_sets.Count >= MaxSetCount) return false;
        if (_sets.Any(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return false;

        _sets.Add(definition);
        Save();
        return true;
    }

    public bool Upsert(string name, IEnumerable<string> keywords)
    {
        if (!TryCreateDefinition(name, keywords, out var definition)) return false;
        var index = _sets.FindIndex(set => set.Name.Equals(definition.Name, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
            _sets[index] = definition;
        else if (_sets.Count < MaxSetCount)
            _sets.Add(definition);
        else
            return false;

        Save();
        return true;
    }

    public bool Remove(string name)
    {
        var index = _sets.FindIndex(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return false;
        _sets.RemoveAt(index);
        Save();
        return true;
    }

    /// <summary>V140-285: puts a removed set back at <paramref name="index"/>, as Undo does, unless its name is taken again.</summary>
    public void Restore(KeywordSetDefinition set, int index)
    {
        ArgumentNullException.ThrowIfNull(set);
        if (_sets.Count >= MaxSetCount || _sets.Any(s => s.Name.Equals(set.Name, StringComparison.OrdinalIgnoreCase)))
            return;

        _sets.Insert(Math.Clamp(index, 0, _sets.Count), set);
        Save();
    }

    public bool Rename(string oldName, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName)) return false;
        var index = _sets.FindIndex(s => s.Name.Equals(oldName, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return false;
        if (_sets.Any(s => s.Name.Equals(newName, StringComparison.OrdinalIgnoreCase)))
            return false;

        _sets[index] = _sets[index] with { Name = newName.Trim() };
        Save();
        return true;
    }

    public KeywordSetApplyResult Apply(string setName, string imagePath, TagGraphService tagService)
    {
        var definition = _sets.FirstOrDefault(s => s.Name.Equals(setName, StringComparison.OrdinalIgnoreCase));
        if (definition is null)
            return new KeywordSetApplyResult(false, 0, Strings.KeywordSetNotFound);

        try
        {
            var result = tagService.ExportSidecarTags(imagePath, definition.Keywords, includeParents: true);
            return new KeywordSetApplyResult(true, definition.Keywords.Count,
                Strings.FormatPlural("KeywordSetAppliedFormat", definition.Keywords.Count, definition.Keywords.Count, definition.Name));
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to apply keyword set {Name} to {Path}", setName, imagePath);
            return new KeywordSetApplyResult(false, 0, Strings.Format(nameof(Strings.KeywordSetApplyFailedFormat), ex.Message));
        }
    }

    public string ExportJson()
    {
        var collection = new KeywordSetCollection(_sets);
        return JsonSerializer.Serialize(collection, JsonOptions);
    }

    public int ImportJson(string json)
    {
        try
        {
            var collection = JsonSerializer.Deserialize<KeywordSetCollection>(json, JsonOptions);
            if (collection?.Sets is null) return 0;

            var imported = 0;
            foreach (var set in collection.Sets)
            {
                if (Add(set.Name, set.Keywords))
                    imported++;
            }
            return imported;
        }
        catch (JsonException ex)
        {
            _log.LogWarning(ex, "Failed to import keyword sets from JSON");
            return 0;
        }
    }

    private void Load()
    {
        if (_storagePath is null || !File.Exists(_storagePath))
        {
            _sets = [];
            return;
        }

        try
        {
            var json = BoundedTextFileReader.ReadUtf8(
                _storagePath,
                BoundedTextFileReader.MaxServiceStateBytes,
                Strings.KeywordSetStoreLabel);
            var collection = JsonSerializer.Deserialize<KeywordSetCollection>(json, JsonOptions);
            _sets = collection?.Sets is not null
                ? new List<KeywordSetDefinition>(collection.Sets)
                : [];
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to load keyword sets from {Path}", _storagePath);
            _sets = [];
        }
    }

    private static bool TryCreateDefinition(
        string name,
        IEnumerable<string> keywords,
        out KeywordSetDefinition definition)
    {
        definition = new KeywordSetDefinition(string.Empty, []);
        if (keywords is null || string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100)
            return false;

        var normalized = keywords
            .Where(keyword => !string.IsNullOrWhiteSpace(keyword))
            .Select(keyword => keyword.Trim())
            .Where(keyword => keyword.Length <= 256)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(keyword => keyword, StringComparer.OrdinalIgnoreCase)
            .Take(MaxKeywordsPerSet + 1)
            .ToList();
        if (normalized.Count == 0 || normalized.Count > MaxKeywordsPerSet)
            return false;

        definition = new KeywordSetDefinition(name.Trim(), normalized);
        return true;
    }

    private void Save()
    {
        if (_storagePath is null) return;

        try
        {
            var dir = Path.GetDirectoryName(_storagePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var json = ExportJson();
            var tempPath = _storagePath + ".tmp";
            File.WriteAllText(tempPath, json, System.Text.Encoding.UTF8);
            File.Move(tempPath, _storagePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to save keyword sets to {Path}", _storagePath);
        }
    }

    private static string? DefaultPath()
    {
        var dir = AppStorage.TryGetAppDirectory();
        return dir is null ? null : Path.Combine(dir, "keyword-sets.json");
    }
}

public sealed record KeywordSetApplyResult(
    bool Success,
    int KeywordsApplied,
    string Message);
