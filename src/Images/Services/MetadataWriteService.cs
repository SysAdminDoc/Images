using System.IO;
using System.Xml;
using System.Xml.Linq;
using Images.Localization;
using ImageMagick;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>What one write did. <paramref name="TargetPath"/> is the photo for a JPEG and the sidecar for anything else.</summary>
public sealed record MetadataWriteResult(string Path, string TargetPath, bool Changed);

public sealed record MetadataWriteFailure(string Path, string Message);

/// <summary>A write to several files, recorded as one group so one Undo puts all of them back.</summary>
public sealed record MetadataBatchResult(
    string BatchId,
    IReadOnlyList<string> Changed,
    int UnchangedCount,
    IReadOnlyList<MetadataWriteFailure> Failed);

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
    private const ushort OffsetTimeOriginalTag = 0x9011;

    // EXIF's own copies of three fields, kept in step when the photo has them.
    private static readonly (MetadataField Field, ushort Tag)[] ExifText =
    [
        (MetadataField.Description, 0x010E),
        (MetadataField.Creator, 0x013B),
        (MetadataField.Copyright, 0x8298)
    ];

    private readonly RecoveryCenterService _recoveryCenter;
    private readonly Func<string, string?> _backup;

    public MetadataWriteService(RecoveryCenterService recoveryCenter, SettingsService settings)
        : this(recoveryCenter, path => WritebackGuardService.EnsureBackup(path, settings))
    {
    }

    /// <param name="backup">Copies a file before it changes and returns where the copy is.</param>
    internal MetadataWriteService(RecoveryCenterService recoveryCenter, Func<string, string?> backup)
    {
        _recoveryCenter = recoveryCenter ?? throw new ArgumentNullException(nameof(recoveryCenter));
        _backup = backup ?? throw new ArgumentNullException(nameof(backup));
    }

    /// <summary>True for a JPEG, which keeps its metadata inside the file.</summary>
    public static bool WritesEmbedded(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".jpe" or ".jfif" or ".jif";

    /// <summary>The file a write changes: the JPEG itself, or the sidecar another program would read first.</summary>
    public static string TargetFor(string path)
        => WritesEmbedded(path) ? path : PhotoFlagSidecar.SidecarPathFor(path);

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

        return new MetadataBatchResult(batchId, changed, unchanged, failed);
    }

    /// <summary>
    /// Sets each field to its value, or removes it when the value is empty, and records the change
    /// under <paramref name="batchId"/>. Throws when the file can't be written; it is then unchanged.
    /// </summary>
    public MetadataWriteResult Write(string path, IReadOnlyDictionary<MetadataField, string> changes, string title, string batchId)
    {
        // A photo deleted or renamed since the edit must not get a sidecar of its own.
        if (!File.Exists(path))
            throw new FileNotFoundException(Strings.Format(nameof(Strings.MetadataWriteMissingFormat), Path.GetFileName(path)), path);

        var target = TargetFor(path);
        if (File.Exists(target) && File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly))
            throw new UnauthorizedAccessException(Strings.Format(nameof(Strings.MetadataWriteReadOnlyFormat), Path.GetFileName(target)));

        var detail = Strings.Format(nameof(Strings.MetadataWriteRecoveryDetailFormat), Path.GetFileName(path));
        if (WritesEmbedded(path))
        {
            if (!WriteEmbedded(path, changes, out var backupPath))
                return new MetadataWriteResult(path, target, Changed: false);

            _recoveryCenter.RecordWriteback(path, title, detail, backupPath, batchId);
            return new MetadataWriteResult(path, target, Changed: true);
        }

        var exists = File.Exists(target);
        var document = exists ? BoundedXmlReader.Load(target, LoadOptions.PreserveWhitespace) : XmpFieldEditor.CreatePacket(wrapped: false);
        if (!XmpFieldEditor.Apply(document, changes))
            return new MetadataWriteResult(path, target, Changed: false);

        var sidecarBackup = exists ? _backup(target) : null;
        SidecarWriter.SaveAtomically(document, target);
        if (exists)
            _recoveryCenter.RecordWriteback(target, title, detail, sidecarBackup, batchId);
        else
            _recoveryCenter.RecordCreatedFile(target, title, detail, batchId);
        return new MetadataWriteResult(path, target, Changed: true);
    }

    /// <summary>Undoes a write or a whole group. Returns how many files were put back and how many could not be.</summary>
    public (int Restored, int Failed) Undo(string batchId)
    {
        var restorable = _recoveryCenter.ListRestorableBatch(batchId).Count;
        var result = _recoveryCenter.RestoreBatch(batchId);
        return (restorable - result.FailedCount, result.FailedCount);
    }

    internal static bool IsWriteFailure(Exception ex)
        => ex is IOException or UnauthorizedAccessException or InvalidDataException or XmlException or
            System.Security.SecurityException or NotSupportedException or ArgumentException;

    private static Dictionary<MetadataField, string> WithoutExisting(
        IReadOnlyDictionary<MetadataField, string> values,
        IReadOnlyDictionary<MetadataField, string> existing)
        => values.Where(value => !existing.ContainsKey(value.Key)).ToDictionary(value => value.Key, value => value.Value);

    private bool WriteEmbedded(string path, IReadOnlyDictionary<MetadataField, string> changes, out string? backupPath)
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
                    exif => EditExif(exif, changes),
                    packet => EditPacket(packet, changes),
                    block => IptcRecords.Apply(block, changes));
            }

            if (!changed)
                return false;

            backupPath = _backup(path);
            File.Replace(temporaryPath, path, null);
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
    private static byte[]? EditExif(byte[]? exif, IReadOnlyDictionary<MetadataField, string> changes)
    {
        var edits = new List<(ExifDirectory, ushort, ExifValue?)>();
        foreach (var (field, raw) in changes)
        {
            var value = MetadataFields.Normalize(field, raw);
            if (field == MetadataField.CaptureDate)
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

    private static void ReadExif(byte[]? exif, Dictionary<MetadataField, string> values)
    {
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
    private static byte[]? EditPacket(byte[]? packet, IReadOnlyDictionary<MetadataField, string> changes)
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

        return XmpFieldEditor.Apply(document, changes) ? MetadataEditService.SerializeXmp(document) : packet;
    }

    private static Dictionary<MetadataField, string> ReadSidecar(string path)
    {
        var sidecarPath = PhotoFlagSidecar.SidecarPathFor(path);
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
            if (!File.Exists(path) || SupportedImageFormats.RequiresGhostscript(path) || BackgroundDecodePolicy.GetHeldType(path) is not null)
                return [];

            byte[]? exif = null;
            byte[]? packet;
            byte[]? block;
            if (WritesEmbedded(path))
            {
                using var stream = MagickSafeReader.OpenSharedRead(path);
                (exif, packet, block) = JpegMetadataSegments.ReadDescriptive(stream);
            }
            else
            {
                using var image = MagickSafeReader.Ping(path, new MagickReadSettings { FrameIndex = 0, FrameCount = 1 });
                packet = image.GetProfile("xmp")?.ToByteArray();
                block = image.GetProfile("iptc")?.ToByteArray();
            }

            var values = block is null ? [] : IptcRecords.Read(block);
            if (packet is not null)
            {
                using var stream = new MemoryStream(packet, 0, packet.AsSpan().TrimEnd((byte)0).Length);
                foreach (var (field, value) in XmpFieldEditor.Read(BoundedXmlReader.Load(stream)))
                    values[field] = value;
            }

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
}
