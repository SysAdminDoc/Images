using System.Collections.Concurrent;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using Images.Localization;
using ImageMagick;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>What one write did. <paramref name="TargetPath"/> is the photo for a JPEG and the sidecar for anything else or for <see cref="MetadataWriteService.ClearSidecarLocation"/>.</summary>
public sealed record MetadataWriteResult(string Path, string TargetPath, bool Changed);

public sealed record MetadataWriteFailure(string Path, string Message);

/// <summary>What Strip location did to a photo and its own sidecar.</summary>
/// <param name="RemovedFromPhoto">How many location fields left the photo itself.</param>
/// <param name="SidecarFailure">Why the sidecar couldn't be changed, or null.</param>
/// <param name="Undoable">True when one Undo can put back what changed.</param>
public sealed record LocationStripResult(int RemovedFromPhoto, bool SidecarCleared, Exception? SidecarFailure, bool Undoable)
{
    internal MetadataStripResult? Photo { get; init; }
    public bool MotionVideoRemoved => Photo?.MotionVideoRemoved == true;

    internal string Describe(string message) => SidecarFailure is not null && MotionVideoRemoved
        ? message + Environment.NewLine + Strings.MainMotionVideoRemoved
        : Photo?.Describe(message, toast: true) ?? message;
}

/// <summary>A write to several files, recorded as one group so one Undo puts all of them back.</summary>
public sealed record MetadataBatchResult(
    string BatchId,
    IReadOnlyList<string> Changed,
    int UnchangedCount,
    IReadOnlyList<MetadataWriteFailure> Failed)
{
    /// <summary>Set when the run's undo copies alone are larger than the size cap.</summary>
    public string? BackupNote { get; init; }
}

/// <summary>
/// Writes <see cref="MetadataField"/> values. A JPEG gets them in its own XMP and IPTC segments
/// with the picture data unchanged; every other file gets them in its XMP sidecar, which is what
/// Lightroom and digiKam do for RAW files. Each changed file is copied first
/// (<see cref="WritebackGuardService"/>) and recorded in <see cref="RecoveryCenterService"/>.
/// A file is replaced only once its new version is complete, so a failure leaves it as it was.
/// </summary>
public sealed class MetadataWriteService
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(MetadataWriteService));

    private const ushort DateTimeOriginalTag = 0x9003;
    private const ushort DateTimeDigitizedTag = 0x9004;
    private const ushort OffsetTimeOriginalTag = 0x9011;

    // The GPS directory's version, latitude and longitude with their hemispheres, and height.
    private const ushort GpsVersionTag = 0x0000;
    private const ushort GpsLatitudeReferenceTag = 0x0001;
    private const ushort GpsLatitudeTag = 0x0002;
    private const ushort GpsLongitudeReferenceTag = 0x0003;
    private const ushort GpsLongitudeTag = 0x0004;
    private const ushort GpsAltitudeReferenceTag = 0x0005;
    private const ushort GpsAltitudeTag = 0x0006;

    // EXIF's own copies of three fields, kept in step when the photo has them.
    private static readonly (MetadataField Field, ushort Tag)[] ExifText =
    [
        (MetadataField.Description, 0x010E),
        (MetadataField.Creator, 0x013B),
        (MetadataField.Copyright, 0x8298)
    ];

    private readonly RecoveryCenterService _recoveryCenter;
    private readonly Func<string, string?> _backup;
    private readonly Lazy<CatalogService?> _catalog;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _locationWrites = new();

    public MetadataWriteService(RecoveryCenterService recoveryCenter, SettingsService settings)
        : this(recoveryCenter, path => WritebackGuardService.EnsureBackup(path, settings), OpenExistingCatalog)
    {
    }

    /// <param name="backup">Copies a file before it changes and returns where the copy is.</param>
    /// <param name="catalog">The catalog whose map positions follow location changes, or null.</param>
    internal MetadataWriteService(RecoveryCenterService recoveryCenter, Func<string, string?> backup, Func<CatalogService?>? catalog = null)
    {
        _recoveryCenter = recoveryCenter ?? throw new ArgumentNullException(nameof(recoveryCenter));
        _backup = backup ?? throw new ArgumentNullException(nameof(backup));
        _catalog = new Lazy<CatalogService?>(catalog ?? (() => null));
    }

    /// <summary>True for a JPEG, which keeps its metadata inside the file.</summary>
    public static bool WritesEmbedded(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".jpe" or ".jfif" or ".jif";

    /// <summary>The file a write changes: the JPEG itself, or the sidecar another program would read first.</summary>
    public static string TargetFor(string path)
        => WritesEmbedded(path) ? path : SidecarCompanionFiles.SidecarPathFor(path);

    /// <summary>
    /// The values the file has now. A JPEG's own metadata comes first and its sidecar fills gaps;
    /// for anything else the sidecar comes first, as it does for the programs that write them.
    /// </summary>
    public static Dictionary<MetadataField, string> Read(string path)
    {
        var embedded = ReadEmbedded(path);
        var sidecar = ReadSidecar(path);
        var (first, second) = WritesEmbedded(path) ? (embedded, sidecar) : (sidecar, embedded);
        foreach (var (field, value) in second)
            first.TryAdd(field, value);
        return first;
    }

    /// <summary>
    /// Writes the values to every file, as one group in the Recovery Center. With
    /// <paramref name="replaceExisting"/> false, a field a file already has keeps its value.
    /// A file that can't be written is listed in the result and left unchanged.
    /// </summary>
    public MetadataBatchResult Apply(
        IEnumerable<string> paths,
        IReadOnlyDictionary<MetadataField, string> values,
        bool replaceExisting,
        string title,
        CancellationToken cancellationToken = default)
    {
        var batchId = Guid.NewGuid().ToString("N");
        using var copies = WritebackGuardService.BeginBatch();
        var changed = new List<string>();
        var failed = new List<MetadataWriteFailure>();
        var unchanged = 0;
        var wanted = values
            .Where(value => MetadataFields.Normalize(value.Key, value.Value).Length > 0)
            .ToDictionary(value => value.Key, value => value.Value);

        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var changes = replaceExisting ? wanted : WithoutExisting(wanted, Read(path));
                if (changes.Count > 0 && Write(path, changes, title, batchId).Changed)
                    changed.Add(path);
                else
                    unchanged++;
            }
            catch (Exception ex) when (IsWriteFailure(ex))
            {
                Log.LogWarning(ex, "Could not write the metadata of {Path}", path);
                failed.Add(new MetadataWriteFailure(path, ex.Message));
            }
        }

        return new MetadataBatchResult(batchId, changed, unchanged, failed) { BackupNote = copies.OverCapNote };
    }

    /// <summary>
    /// V140-189: gives each planned photo its new capture date and moves the digitized dates it
    /// already has (EXIF's, and XMP's CreateDate) by the same <paramref name="shift"/>, as one
    /// Recovery Center group. Skipped rows are left alone.
    /// </summary>
    public MetadataBatchResult ShiftCaptureTimes(
        IEnumerable<CaptureTimeShiftRow> rows,
        TimeSpan shift,
        string title,
        CancellationToken cancellationToken = default)
    {
        var batchId = Guid.NewGuid().ToString("N");
        using var copies = WritebackGuardService.BeginBatch();
        var changed = new List<string>();
        var failed = new List<MetadataWriteFailure>();
        var unchanged = 0;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (row is not { Status: CaptureTimeShiftStatus.Shifted, After: { } after })
                continue;

            try
            {
                if (Write(row.Path, new Dictionary<MetadataField, string> { [MetadataField.CaptureDate] = after }, title, batchId, shift).Changed)
                    changed.Add(row.Path);
                else
                    unchanged++;
            }
            catch (Exception ex) when (IsWriteFailure(ex))
            {
                Log.LogWarning(ex, "Could not shift the capture time of {Path}", row.Path);
                failed.Add(new MetadataWriteFailure(row.Path, ex.Message));
            }
        }

        return new MetadataBatchResult(batchId, changed, unchanged, failed) { BackupNote = copies.OverCapNote };
    }

    /// <summary>
    /// Sets each field to its value, or removes it when the value is empty, and records the change
    /// under <paramref name="batchId"/>. Throws when the file can't be written; it is then unchanged.
    /// </summary>
    public MetadataWriteResult Write(string path, IReadOnlyDictionary<MetadataField, string> changes, string title, string batchId)
        => Write(path, changes, title, batchId, TimeSpan.Zero);

    /// <param name="dateShift">Also moves the digitized dates the file has by this much; zero leaves them.</param>
    private MetadataWriteResult Write(string path, IReadOnlyDictionary<MetadataField, string> changes, string title, string batchId, TimeSpan dateShift)
    {
        // A photo deleted or renamed since the edit must not get a sidecar of its own.
        if (!File.Exists(path))
            throw new FileNotFoundException(Strings.Format(nameof(Strings.MetadataWriteMissingFormat), Path.GetFileName(path)), path);

        var target = TargetFor(path);
        ThrowIfReadOnly(target);
        if (WritesEmbedded(path))
        {
            if (!WriteEmbedded(path, changes, dateShift, out var backupPath))
                return new MetadataWriteResult(path, target, Changed: false);

            _recoveryCenter.RecordWriteback(path, title, RecoveryDetail(path), backupPath, batchId);
            Written(path, changes, batchId);
            return new MetadataWriteResult(path, target, Changed: true);
        }

        return WriteSidecar(path, target, changes, title, batchId, dateShift);
    }

    /// <summary>
    /// V140-243: empties the location in the photo's XMP sidecar, a JPEG's too, whose other writes
    /// go into the file itself. Never creates a sidecar. Recorded under <paramref name="batchId"/>.
    /// </summary>
    public MetadataWriteResult ClearSidecarLocation(string path, string title, string batchId)
    {
        var sidecar = SidecarCompanionFiles.SidecarPathFor(path);
        if (!File.Exists(path) || !File.Exists(sidecar))
            return new MetadataWriteResult(path, sidecar, Changed: false);

        ThrowIfReadOnly(sidecar);
        return WriteSidecar(path, sidecar, new Dictionary<MetadataField, string> { [MetadataField.Location] = string.Empty }, title, batchId, TimeSpan.Zero);
    }

    /// <summary>
    /// Strip location, as one Recovery Center group under <paramref name="batchId"/>: the location
    /// leaves the photo, the catalog's pin and the photo's own sidecar. When the sidecar can't be
    /// written, the photo keeps its change and the Undo for it, and the failure comes back in the
    /// result; a failure in the photo itself throws. Reads and writes files, so keep it off the
    /// window's thread.
    /// </summary>
    public LocationStripResult StripLocation(string path, string title, string batchId)
    {
        string? backupPath = null;
        var result = MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps, () => backupPath = _backup(path));
        var removed = result.RemovedCount;
        if (removed > 0)
        {
            var name = Path.GetFileName(path);
            _recoveryCenter.RecordWriteback(
                path,
                title,
                result.Describe(removed == 1
                    ? Strings.Format(nameof(Strings.MainGpsWritebackDetailOneFormat), name)
                    : Strings.Format(nameof(Strings.MainGpsWritebackDetailManyFormat), removed, name)),
                backupPath,
                batchId);
            // V140-245: the catalog's pin goes too, and comes back with Undo.
            RecordLocationChange(path, batchId);
        }

        var cleared = false;
        Exception? sidecarFailure = null;
        try
        {
            cleared = ClearSidecarLocation(path, title, batchId).Changed;
        }
        catch (Exception ex) when (IsWriteFailure(ex))
        {
            Log.LogWarning(ex, "Could not remove the location from the sidecar of {Path}", path);
            sidecarFailure = ex;
        }

        return new LocationStripResult(removed, cleared, sidecarFailure, _recoveryCenter.ListRestorableBatch(batchId).Count > 0)
        {
            Photo = result
        };
    }

    private static void ThrowIfReadOnly(string target)
    {
        if (File.Exists(target) && File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly))
            throw new UnauthorizedAccessException(Strings.Format(nameof(Strings.MetadataWriteReadOnlyFormat), Path.GetFileName(target)));
    }

    private static string RecoveryDetail(string path)
        => Strings.Format(nameof(Strings.MetadataWriteRecoveryDetailFormat), Path.GetFileName(path));

    private MetadataWriteResult WriteSidecar(string path, string target, IReadOnlyDictionary<MetadataField, string> changes, string title, string batchId, TimeSpan dateShift)
    {
        var detail = RecoveryDetail(path);
        var exists = File.Exists(target);
        var document = exists ? BoundedXmlReader.Load(target, LoadOptions.PreserveWhitespace) : XmpFieldEditor.CreatePacket(wrapped: false);
        if (!(XmpFieldEditor.Apply(document, changes) | XmpFieldEditor.ShiftDigitizedDates(document, dateShift)))
            return new MetadataWriteResult(path, target, Changed: false);

        var sidecarBackup = exists ? _backup(target) : null;
        SidecarWriter.SaveAtomically(document, target);
        if (exists)
            _recoveryCenter.RecordWriteback(target, title, detail, sidecarBackup, batchId);
        else
            _recoveryCenter.RecordCreatedFile(target, title, detail, batchId);
        Written(path, changes, batchId);
        return new MetadataWriteResult(path, target, Changed: true);
    }

    /// <summary>Undoes a write or a whole group. Returns how many files were put back and how many could not be.</summary>
    public (int Restored, int Failed) Undo(string batchId)
    {
        var restorable = _recoveryCenter.ListRestorableBatch(batchId).Count;
        var result = _recoveryCenter.RestoreBatch(batchId);
        if (_locationWrites.TryRemove(batchId, out var photos))
        {
            foreach (var photo in photos.Keys)
                RefreshCatalogLocation(photo);
        }

        return (restorable - result.FailedCount, result.FailedCount);
    }

    /// <summary>The catalog's map shows a new or removed location at once, and again after Undo.</summary>
    private void Written(string path, IReadOnlyDictionary<MetadataField, string> changes, string batchId)
    {
        if (changes.ContainsKey(MetadataField.Location))
            RecordLocationChange(path, batchId);
    }

    /// <summary>
    /// V140-245: tells the catalog about a location change made outside this service, such as Strip
    /// location rewriting a JPEG, and again when <see cref="Undo"/> puts <paramref name="batchId"/> back.
    /// Reads the file, so keep it off the window's thread.
    /// </summary>
    public void RecordLocationChange(string path, string batchId)
    {
        _locationWrites.GetOrAdd(batchId, _ => new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase))[path] = 0;
        RefreshCatalogLocation(path);
    }

    private void RefreshCatalogLocation(string path)
    {
        if (_catalog.Value is { } catalog)
            RefreshCatalogLocation(catalog, path);
    }

    private static void RefreshCatalogLocation(CatalogService catalog, string path)
    {
        GpsText? position = GpsText.TryParse(Read(path).GetValueOrDefault(MetadataField.Location), out var read) ? read : null;
        catalog.RefreshLocation(path, position?.Latitude, position?.Longitude);
    }

    /// <summary>
    /// V140-134: the catalog's map follows the files the Recovery Center put back, whatever wrote
    /// them. Only updates a catalog that's already there.
    /// </summary>
    public static void RefreshCatalogAfterRestore(IReadOnlyList<string> restoredPaths)
    {
        if (restoredPaths.Count > 0 && OpenExistingCatalog() is { } catalog)
            RefreshCatalogLocations(catalog, restoredPaths);
    }

    /// <summary>Gives each photo behind <paramref name="changedPaths"/> the location it holds now.</summary>
    internal static void RefreshCatalogLocations(CatalogService catalog, IEnumerable<string> changedPaths)
    {
        foreach (var photo in changedPaths.SelectMany(PhotosFor).Distinct(StringComparer.OrdinalIgnoreCase))
            RefreshCatalogLocation(catalog, photo);
    }

    /// <summary>A photo stands for itself. <c>photo.jpg.xmp</c> stands for photo.jpg, and <c>photo.xmp</c> for every photo.* beside it.</summary>
    private static IEnumerable<string> PhotosFor(string path)
    {
        if (!Path.GetExtension(path).Equals(".xmp", StringComparison.OrdinalIgnoreCase))
            return [path];

        var stem = path[..^4];
        if (File.Exists(stem))
            return [stem];

        try
        {
            var folder = Path.GetDirectoryName(stem);
            return string.IsNullOrEmpty(folder) || !Directory.Exists(folder)
                ? []
                : Directory.EnumerateFiles(folder, Path.GetFileName(stem) + ".*")
                    .Where(file => !Path.GetExtension(file).Equals(".xmp", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
        }
        catch (Exception ex) when (IsWriteFailure(ex))
        {
            Log.LogDebug(ex, "Could not list the photos beside {Path}", path);
            return [];
        }
    }

    // A location change never creates a catalog; it only updates one that's already there.
    private static CatalogService? OpenExistingCatalog()
    {
        var path = CatalogService.DefaultCatalogPath;
        return path is not null && File.Exists(path) ? new CatalogService(path) : null;
    }

    internal static bool IsWriteFailure(Exception ex)
        => ex is IOException or UnauthorizedAccessException or InvalidDataException or XmlException or
            System.Security.SecurityException or NotSupportedException or ArgumentException;

    private static Dictionary<MetadataField, string> WithoutExisting(
        IReadOnlyDictionary<MetadataField, string> values,
        IReadOnlyDictionary<MetadataField, string> existing)
        => values.Where(value => !existing.ContainsKey(value.Key)).ToDictionary(value => value.Key, value => value.Value);

    private bool WriteEmbedded(string path, IReadOnlyDictionary<MetadataField, string> changes, TimeSpan dateShift, out string? backupPath)
    {
        backupPath = null;
        var folder = Path.GetDirectoryName(path) ?? ".";
        var temporaryPath = Path.Combine(folder, $".images-{Guid.NewGuid():N}{Path.GetExtension(path)}.tmp");
        try
        {
            bool changed;
            using (var source = MagickSafeReader.OpenSharedRead(path))
            using (var destination = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write))
            {
                changed = JpegMetadataSegments.RewriteMetadata(
                    source,
                    destination,
                    exif => EditExif(exif, changes, dateShift),
                    packet => EditPacket(packet, changes, dateShift),
                    block => IptcRecords.Apply(block, changes));
            }

            if (!changed)
                return false;

            backupPath = _backup(path);
            // V140-266: with "Keep the original modified date" on, a culling session doesn't
            // reorder a folder sorted by date.
            var keptDate = ModifiedDatePolicy.Capture(path);
            AtomicFileReplace.ReplaceExisting(temporaryPath, path);
            ModifiedDatePolicy.Stamp(path, keptDate);
            return true;
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    /// <summary>
    /// The capture date goes in EXIF, where cameras put it and where Images and most viewers read
    /// it. Description, creator and copyright are changed there only when EXIF already has them.
    /// </summary>
    private static byte[]? EditExif(byte[]? exif, IReadOnlyDictionary<MetadataField, string> changes, TimeSpan dateShift)
    {
        var edits = new List<(ExifDirectory, ushort, ExifValue?)>();
        if (dateShift != TimeSpan.Zero &&
            CaptureDateText.TryParse(ExifDirectoryEditor.Read(exif, ExifDirectory.Details, DateTimeDigitizedTag)?.AsText(), out var digitized) &&
            CaptureTimeShift.TryAdd(digitized.Local, dateShift, out var moved))
        {
            edits.Add((ExifDirectory.Details, DateTimeDigitizedTag, ExifValue.Text((digitized with { Local = moved }).ToExif().DateTime)));
        }

        foreach (var (field, raw) in changes)
        {
            var value = MetadataFields.Normalize(field, raw);
            if (field == MetadataField.Location)
            {
                GpsText? position = GpsText.TryParse(value, out var parsed) ? parsed : null;
                edits.AddRange(LocationEdits(position));
            }
            else if (field == MetadataField.CaptureDate)
            {
                string? dateTime = null;
                string? offset = null;
                if (CaptureDateText.TryParse(value, out var date))
                    (dateTime, offset) = date.ToExif();
                edits.Add((ExifDirectory.Details, DateTimeOriginalTag, dateTime is null ? null : ExifValue.Text(dateTime)));
                edits.Add((ExifDirectory.Details, OffsetTimeOriginalTag, offset is null ? null : ExifValue.Text(offset)));
            }
            else if (Array.FindIndex(ExifText, text => text.Field == field) is var index and >= 0 &&
                     ExifDirectoryEditor.Read(exif, ExifDirectory.Main, ExifText[index].Tag) is not null)
            {
                edits.Add((ExifDirectory.Main, ExifText[index].Tag, value.Length == 0 ? null : ExifValue.Text(value)));
            }
        }

        return edits.Count == 0 ? exif : ExifDirectoryEditor.Apply(exif, edits);
    }

    private static IEnumerable<(ExifDirectory, ushort, ExifValue?)> LocationEdits(GpsText? position)
    {
        ExifValue? Ascii(string text) => position is null ? null : ExifValue.Text(text);
        var height = position?.Altitude;
        return
        [
            (ExifDirectory.Location, GpsVersionTag, position is null ? null : ExifValue.Bytes(2, 3, 0, 0)),
            (ExifDirectory.Location, GpsLatitudeReferenceTag, Ascii(position?.Latitude < 0 ? "S" : "N")),
            (ExifDirectory.Location, GpsLatitudeTag, position is { } north ? ExifValue.Rationals(GpsText.ExifDegrees(north.Latitude)) : null),
            (ExifDirectory.Location, GpsLongitudeReferenceTag, Ascii(position?.Longitude < 0 ? "W" : "E")),
            (ExifDirectory.Location, GpsLongitudeTag, position is { } east ? ExifValue.Rationals(GpsText.ExifDegrees(east.Longitude)) : null),
            (ExifDirectory.Location, GpsAltitudeReferenceTag, height is { } below ? ExifValue.Bytes(below < 0 ? (byte)1 : (byte)0) : null),
            (ExifDirectory.Location, GpsAltitudeTag, height is { } meters ? ExifValue.Rationals(((uint)Math.Round(Math.Abs(meters) * 100), 100)) : null)
        ];
    }

    /// <summary>
    /// The location in a block of EXIF data, read from its bytes. Magick.NET drops coordinates
    /// stored as signed rationals (type 10), which some phones write, so its readers ask here
    /// when their own values come back empty.
    /// </summary>
    internal static bool TryReadExifLocation(byte[]? exif, out GpsText position)
        => GpsText.TryFromExif(
            ExifDirectoryEditor.Read(exif, ExifDirectory.Location, GpsLatitudeTag)?.AsNumbers(),
            ExifDirectoryEditor.Read(exif, ExifDirectory.Location, GpsLatitudeReferenceTag)?.AsText(),
            ExifDirectoryEditor.Read(exif, ExifDirectory.Location, GpsLongitudeTag)?.AsNumbers(),
            ExifDirectoryEditor.Read(exif, ExifDirectory.Location, GpsLongitudeReferenceTag)?.AsText(),
            ExifDirectoryEditor.Read(exif, ExifDirectory.Location, GpsAltitudeTag)?.AsNumbers(),
            ExifDirectoryEditor.Read(exif, ExifDirectory.Location, GpsAltitudeReferenceTag)?.Data.FirstOrDefault(),
            out position);

    private static void ReadExif(byte[]? exif, Dictionary<MetadataField, string> values)
    {
        if (TryReadExifLocation(exif, out var position))
            values[MetadataField.Location] = position.ToText();

        var taken = ExifDirectoryEditor.Read(exif, ExifDirectory.Details, DateTimeOriginalTag)?.AsText();
        var offset = ExifDirectoryEditor.Read(exif, ExifDirectory.Details, OffsetTimeOriginalTag)?.AsText();
        if (CaptureDateText.TryParse($"{taken} {offset}", out var date))
            values[MetadataField.CaptureDate] = date.ToXmp();

        foreach (var (field, tag) in ExifText)
        {
            if (ExifDirectoryEditor.Read(exif, ExifDirectory.Main, tag)?.AsText() is { Length: > 0 } text)
                values.TryAdd(field, MetadataFields.Normalize(field, text));
        }
    }

    /// <summary>Returns the same packet when nothing changes. A packet that can't be read is never replaced.</summary>
    private static byte[]? EditPacket(byte[]? packet, IReadOnlyDictionary<MetadataField, string> changes, TimeSpan dateShift)
    {
        XDocument document;
        if (packet is null)
        {
            if (changes.Values.All(value => string.IsNullOrWhiteSpace(value)))
                return null;
            document = XmpFieldEditor.CreatePacket(wrapped: true);
        }
        else
        {
            using var stream = new MemoryStream(packet, 0, packet.AsSpan().TrimEnd((byte)0).Length);
            document = BoundedXmlReader.Load(stream);
        }

        return XmpFieldEditor.Apply(document, changes) | XmpFieldEditor.ShiftDigitizedDates(document, dateShift)
            ? MetadataEditService.SerializeXmp(document)
            : packet;
    }

    private static Dictionary<MetadataField, string> ReadSidecar(string path)
    {
        var sidecarPath = SidecarCompanionFiles.SidecarPathFor(path);
        if (!File.Exists(sidecarPath))
            return [];

        try
        {
            return XmpFieldEditor.Read(BoundedXmlReader.Load(sidecarPath));
        }
        catch (Exception ex) when (IsWriteFailure(ex))
        {
            Log.LogDebug(ex, "Could not read the sidecar of {Path}", path);
            return [];
        }
    }

    private static Dictionary<MetadataField, string> ReadEmbedded(string path)
    {
        try
        {
            if (!File.Exists(path) || SupportedImageFormats.RequiresGhostscript(path))
                return [];

            if (!WritesEmbedded(path))
                return ViewDecoder.ReadBatch([new BrowseFile(path, BrowseRead.Embedded)])[0].Embedded ?? [];

            // JPEG uses the bounded segment reader and never opens an image decoder.
            if (BackgroundDecodePolicy.GetHeldType(path) is not null)
                return [];
            using var stream = MagickSafeReader.OpenSharedRead(path);
            var (exif, packet, block) = JpegMetadataSegments.ReadDescriptive(stream);
            var values = ReadProfiles(packet, block);
            if (exif is not null)
                ReadExif(exif, values);
            return values;
        }
        catch (Exception ex) when (IsWriteFailure(ex) || ex is MagickException or InvalidOperationException or EndOfStreamException)
        {
            Log.LogDebug(ex, "Could not read the metadata of {Path}", path);
            return [];
        }
    }

    internal static Dictionary<MetadataField, string> ExtractEmbedded(MagickImage image)
        => ReadProfiles(image.GetProfile("xmp")?.ToByteArray(), image.GetProfile("iptc")?.ToByteArray());

    private static Dictionary<MetadataField, string> ReadProfiles(byte[]? packet, byte[]? block)
    {
        var values = block is null ? [] : IptcRecords.Read(block);
        if (packet is not null)
        {
            using var stream = new MemoryStream(packet, 0, packet.AsSpan().TrimEnd((byte)0).Length);
            foreach (var (field, value) in XmpFieldEditor.Read(BoundedXmlReader.Load(stream)))
                values[field] = value;
        }
        return values;
    }
}
