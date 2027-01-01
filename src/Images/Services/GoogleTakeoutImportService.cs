using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public enum TakeoutRowStatus
{
    Ready,
    NothingToImport,
    PhotoMissing,
    Unreadable,
}

/// <summary>One Google Photos details file and what it holds for its photo.</summary>
public sealed record TakeoutRow(
    string JsonPath,
    string? PhotoPath,
    DateTimeOffset? Taken,
    string? Place,
    string? Description,
    IReadOnlyList<string> People,
    TakeoutRowStatus Status);

public sealed record TakeoutPlan(string Root, IReadOnlyList<TakeoutRow> Rows)
{
    public int ReadyCount => Rows.Count(row => row.Status == TakeoutRowStatus.Ready);
}

public sealed record TakeoutImportResult(
    int Written,
    int Failed,
    string Message)
{
    /// <summary>The Recovery Center group of the sidecars this import wrote, or null when it wrote none.</summary>
    public string? BatchId { get; init; }

    /// <summary>Set when the import's undo copies alone are larger than the size cap.</summary>
    public string? BackupNote { get; init; }
}

/// <summary>
/// V140-191: reads the <c>.json</c> details Google Takeout writes beside each photo (date taken,
/// place, description and people) and saves them to the photo's XMP sidecar. The photos are never
/// changed. A details file is paired with its photo across the parts of a split export.
/// </summary>
public sealed class GoogleTakeoutImportService
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(GoogleTakeoutImportService));
    private static readonly XNamespace Imv = "https://github.com/SysAdminDoc/Images/ns/1.0/";

    // "photo.jpg(1).json" or "photo.jpg.supplemental-metadata(1).json" belongs to "photo(1).jpg".
    private static readonly Regex Counter = new(@"^(?<base>.*?)(?<n>\(\d+\))$", RegexOptions.CultureInvariant);
    private const string Supplemental = "supplemental-metadata";
    private const int MaxJsonBytes = 1024 * 1024;

    private readonly RecoveryCenterService _recoveryCenter;
    private readonly Func<string, string?> _backup;

    public GoogleTakeoutImportService(RecoveryCenterService? recoveryCenter = null, SettingsService? settings = null)
    {
        _recoveryCenter = recoveryCenter ?? new RecoveryCenterService();
        var backupSettings = settings ?? SettingsService.Instance;
        _backup = path => WritebackGuardService.EnsureBackup(path, backupSettings);
    }

    /// <summary>Reads every details file under <paramref name="root"/> and pairs it with its photo. Nothing is written.</summary>
    public static TakeoutPlan Plan(string root, CancellationToken cancellationToken = default)
    {
        var folder = Path.GetFullPath(root);
        var photosByName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var jsonFiles = new List<string>();
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };
        foreach (var path in Directory.EnumerateFiles(folder, "*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                jsonFiles.Add(path);
            else if (SupportedImageFormats.IsSupported(path))
            {
                var name = Path.GetFileName(path);
                if (!photosByName.TryGetValue(name, out var list))
                    photosByName[name] = list = [];
                list.Add(path);
            }
        }

        var rows = new List<TakeoutRow>();
        foreach (var json in jsonFiles.Order(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadDetails(json) is not { } details)
                continue;
            if (details.Unreadable)
            {
                rows.Add(new TakeoutRow(json, null, null, null, null, [], TakeoutRowStatus.Unreadable));
                continue;
            }

            var photo = FindPhoto(folder, json, details.Title, photosByName);
            var hasDetails = details.Taken is not null || details.Place is not null || details.Description is not null || details.People.Count > 0;
            var status = photo is null ? TakeoutRowStatus.PhotoMissing
                : hasDetails ? TakeoutRowStatus.Ready
                : TakeoutRowStatus.NothingToImport;
            rows.Add(new TakeoutRow(json, photo, details.Taken, details.Place, details.Description, details.People, status));
            if (photo is not null && hasDetails && EditedCopy(photo, photosByName) is { } edited)
                rows.Add(new TakeoutRow(json, edited, details.Taken, details.Place, details.Description, details.People, status));
        }

        return new TakeoutPlan(folder, rows);
    }

    /// <summary>Writes the ready rows to sidecars, as one group in the Recovery Center.</summary>
    public TakeoutImportResult Apply(TakeoutPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var batchId = Guid.NewGuid().ToString("N");
        using var copies = WritebackGuardService.BeginBatch();
        var written = 0;
        var failed = 0;
        foreach (var row in plan.Rows.Where(row => row.Status == TakeoutRowStatus.Ready && row.PhotoPath is not null))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (WriteSidecar(row, batchId))
                    written++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or System.Xml.XmlException or InvalidDataException)
            {
                failed++;
                Log.LogWarning(ex, "Could not write Google Takeout details for {Path}", row.PhotoPath);
            }
        }

        var message = written == 0 && failed == 0
            ? Strings.Get("TakeoutNothingWritten")
            : (written == 1 ? Strings.Get("TakeoutImportedOne") : Strings.Format("TakeoutImportedManyFormat", written)) +
              (failed > 0 ? " " + Strings.Format("TakeoutImportFailedFormat", failed) : "");
        return new TakeoutImportResult(written, failed, message)
        {
            BatchId = written > 0 ? batchId : null,
            BackupNote = copies.OverCapNote,
        };
    }

    /// <summary>Puts back every sidecar one import changed and removes the ones it created.</summary>
    public (int Restored, int Failed) Undo(string batchId)
    {
        var restorable = _recoveryCenter.ListRestorableBatch(batchId).Count;
        var result = _recoveryCenter.RestoreBatch(batchId);
        return (restorable - result.FailedCount, result.FailedCount);
    }

    private bool WriteSidecar(TakeoutRow row, string batchId)
    {
        var photo = row.PhotoPath!;
        var sidecarPath = SidecarCompanionFiles.SidecarPathFor(photo);
        var exists = File.Exists(sidecarPath);
        var document = exists ? BoundedXmlReader.Load(sidecarPath, LoadOptions.None) : XmpFieldEditor.CreatePacket(wrapped: false);
        var current = XmpFieldEditor.Read(document);

        // A value the sidecar already holds was set by someone on purpose, so it stays.
        var changes = new Dictionary<MetadataField, string>();
        if (row.Taken is { } taken && !current.ContainsKey(MetadataField.CaptureDate))
            changes[MetadataField.CaptureDate] = new CaptureDateText(taken.DateTime, taken.Offset).ToXmp();
        if (row.Place is { } place && !current.ContainsKey(MetadataField.Location))
            changes[MetadataField.Location] = place;
        if (row.Description is { } description && !current.ContainsKey(MetadataField.Description))
            changes[MetadataField.Description] = description;
        if (row.People.Count > 0)
        {
            var info = MetadataFields.Info(MetadataField.Keywords);
            var keywords = MetadataFields.SplitList(info, current.GetValueOrDefault(MetadataField.Keywords, ""));
            var merged = keywords.Concat(row.People.Select(name => "person:" + name)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (merged.Count > keywords.Count)
                changes[MetadataField.Keywords] = MetadataFields.JoinList(info, merged);
        }

        if (!XmpFieldEditor.Apply(document, changes))
            return false;

        document.Descendants((XNamespace)"http://www.w3.org/1999/02/22-rdf-syntax-ns#" + "Description").First()
            .SetAttributeValue(Imv + "GoogleTakeoutImportedUtc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        var title = Strings.Get("TakeoutRecoveryTitle");
        var detail = Strings.Format("TakeoutRecoveryDetailFormat", Path.GetFileName(photo));
        var backup = exists ? _backup(sidecarPath) : null;
        SidecarWriter.SaveAtomically(document, sidecarPath);
        if (exists)
            _recoveryCenter.RecordWriteback(sidecarPath, title, detail, backup, batchId);
        else
            _recoveryCenter.RecordCreatedFile(sidecarPath, title, detail, batchId);
        return true;
    }

    private sealed record Details(string? Title, DateTimeOffset? Taken, string? Place, string? Description, IReadOnlyList<string> People, bool Unreadable = false);

    /// <summary>A photo's details, or null for the album and account files Takeout also writes.</summary>
    private static Details? ReadDetails(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(BoundedTextFileReader.ReadUtf8(path, MaxJsonBytes, Strings.GoogleTakeoutDetailsLabel));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("photoTakenTime", out var takenTime))
                return null;

            var title = Text(root, "title");
            DateTimeOffset? taken = null;
            if (takenTime.ValueKind == JsonValueKind.Object && Text(takenTime, "timestamp") is { } stamp &&
                long.TryParse(stamp, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds != 0 &&
                seconds is > -4_733_510_400L and < 253_402_300_800L)
            {
                var instant = DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime();
                // Scanned prints carry old dates; only a date past tomorrow or before photography is refused.
                if (instant.DateTime >= CaptureTimeShift.Earliest && instant <= DateTimeOffset.Now.AddDays(2))
                    taken = instant;
            }

            var place = Place(root, "geoData") ?? Place(root, "geoDataExif");
            var people = root.TryGetProperty("people", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray()
                    .Select(person => person.ValueKind == JsonValueKind.Object ? Text(person, "name") : null)
                    .Where(name => name is not null)
                    .Select(name => name!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList()
                : [];
            return new Details(title, taken, place, Text(root, "description"), people);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            Log.LogDebug(ex, "Could not read Google Takeout details {Path}", path);
            return new Details(null, null, null, null, [], Unreadable: true);
        }
    }

    private static string? Text(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return null;
        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static string? Place(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var geo) || geo.ValueKind != JsonValueKind.Object ||
            !geo.TryGetProperty("latitude", out var lat) || !lat.TryGetDouble(out var latitude) ||
            !geo.TryGetProperty("longitude", out var lon) || !lon.TryGetDouble(out var longitude))
        {
            return null;
        }

        // Google writes 0, 0 for a photo with no place.
        if (latitude == 0 && longitude == 0)
            return null;
        return GpsText.TryParse(string.Create(CultureInfo.InvariantCulture, $"{latitude}, {longitude}"), out var position)
            ? position.ToText()
            : null;
    }

    /// <summary>
    /// The photo a details file describes. Its name comes from the file's title, or from its own
    /// name when the title is missing, and a name Takeout cut short is matched by its start. A photo
    /// in the same folder wins, then one in a folder of the same name in another part of the export.
    /// </summary>
    private static string? FindPhoto(string root, string json, string? title, Dictionary<string, List<string>> photosByName)
    {
        var name = Path.GetFileName(json)[..^".json".Length];
        string? counter = null;
        if (Counter.Match(name) is { Success: true } numbered)
        {
            name = numbered.Groups["base"].Value;
            counter = numbered.Groups["n"].Value;
        }

        var dot = name.LastIndexOf('.');
        if (dot > 0 && name.LastIndexOf('.', dot - 1) > 0 && name.Length - dot > 1 &&
            Supplemental.StartsWith(name[(dot + 1)..], StringComparison.OrdinalIgnoreCase))
        {
            name = name[..dot];
        }

        string WithCounter(string fileName) => counter is null
            ? fileName
            : Path.GetFileNameWithoutExtension(fileName) + counter + Path.GetExtension(fileName);

        var directory = Path.GetDirectoryName(json) ?? root;
        foreach (var candidate in new[] { title, name }.Where(item => !string.IsNullOrWhiteSpace(item)).Select(item => WithCounter(item!)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (photosByName.TryGetValue(candidate, out var matches) && Pick(matches, directory) is { } photo)
                return photo;
        }

        // A long name is cut short in the export, on the photo or on the details file.
        var full = WithCounter(title ?? name);
        var fullStem = Path.GetFileNameWithoutExtension(full);
        var cut = photosByName
            .Where(pair => pair.Key.Length >= 40 &&
                           (fullStem.StartsWith(Path.GetFileNameWithoutExtension(pair.Key), StringComparison.OrdinalIgnoreCase) &&
                            Path.GetExtension(pair.Key).Equals(Path.GetExtension(full), StringComparison.OrdinalIgnoreCase) ||
                            pair.Key.StartsWith(name, StringComparison.OrdinalIgnoreCase) && name.Length >= 40))
            .SelectMany(pair => pair.Value)
            .ToList();
        return Pick(cut, directory);
    }

    private static string? Pick(IReadOnlyList<string> matches, string directory)
    {
        if (matches.FirstOrDefault(path => string.Equals(Path.GetDirectoryName(path), directory, StringComparison.OrdinalIgnoreCase)) is { } beside)
            return beside;

        var album = Path.GetFileName(directory);
        var sameAlbum = matches.Where(path => string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), album, StringComparison.OrdinalIgnoreCase)).ToList();
        if (sameAlbum.Count == 1)
            return sameAlbum[0];
        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>Google Photos saves an edited copy as "photo-edited.jpg" with no details file of its own.</summary>
    private static string? EditedCopy(string photo, Dictionary<string, List<string>> photosByName)
    {
        var edited = Path.GetFileNameWithoutExtension(photo) + "-edited" + Path.GetExtension(photo);
        var directory = Path.GetDirectoryName(photo);
        return photosByName.TryGetValue(edited, out var matches)
            ? matches.FirstOrDefault(path => string.Equals(Path.GetDirectoryName(path), directory, StringComparison.OrdinalIgnoreCase))
            : null;
    }
}
