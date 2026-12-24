using System.Globalization;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using ImageMagick;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public sealed record ImportInboxItem(
    string Path,
    string FileName,
    string Folder,
    long SizeBytes,
    string SizeText,
    DateTimeOffset ModifiedUtc,
    string Sha256,
    bool IsDuplicateInInbox,
    bool IsDuplicateInDestination,
    int DuplicateOrdinal,
    int DuplicateCount,
    string StatusText)
{
    public bool IsDuplicate => IsDuplicateInInbox || IsDuplicateInDestination;
}

public sealed record ImportInboxScanResult(
    IReadOnlyList<ImportInboxItem> Items,
    int SourceCount,
    int FailedCount,
    int DuplicateCount,
    int DestinationDuplicateCount);

public sealed record ImportInboxCommitRequest(
    string SourcePath,
    string DestinationFolder,
    string TagsText,
    int? Rating,
    bool StripGps,
    bool MoveOriginal);

public sealed record ImportInboxCommitMove(
    string SourcePath,
    string DestinationPath,
    bool MovedOriginal);

public sealed record ImportInboxFailure(string Path, string Error);

public sealed record ImportInboxCommitResult(
    IReadOnlyList<ImportInboxCommitMove> Imported,
    IReadOnlyList<ImportInboxFailure> Failed)
{
    public int ImportedCount => Imported.Count;
    public int FailedCount => Failed.Count;
}

public sealed class ImportInboxService
{
    internal const long MaxSidecarRollbackBytes = 16L * 1024 * 1024;

    private static readonly ILogger Log = Images.Services.Log.Get(nameof(ImportInboxService));
    private readonly TagGraphService _tagGraph;

    private readonly SettingsService _settings;
    private readonly RecoveryCenterService _recoveryCenter;

    public ImportInboxService(
        TagGraphService? tagGraph = null,
        SettingsService? settings = null,
        RecoveryCenterService? recoveryCenter = null)
    {
        _tagGraph = tagGraph ?? new TagGraphService();
        _settings = settings ?? SettingsService.Instance;
        _recoveryCenter = recoveryCenter ?? new RecoveryCenterService();
    }

    public ImportInboxScanResult BuildInbox(
        IEnumerable<string> roots,
        string? destinationFolder = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roots);

        var failed = 0;
        var files = CollectSupportedFiles(roots, ref failed, cancellationToken);
        var snapshots = new List<ImportSnapshot>(files.Count);

        foreach (var path in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length <= 0)
                {
                    failed++;
                    continue;
                }

                snapshots.Add(new ImportSnapshot(
                    info.FullName,
                    info.Name,
                    info.DirectoryName ?? "",
                    info.Length,
                    new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                    ComputeSha256(info.FullName, cancellationToken)));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
            {
                failed++;
                Log.LogDebug(ex, "Could not stage import inbox item {Path}", path);
            }
        }

        var destinationHashes = HashDestination(destinationFolder, cancellationToken);
        var items = new List<ImportInboxItem>(snapshots.Count);
        foreach (var group in snapshots.GroupBy(snapshot => snapshot.Sha256, StringComparer.OrdinalIgnoreCase))
        {
            var orderedGroup = group
                .OrderBy(snapshot => snapshot.FileName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(snapshot => snapshot.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var isDuplicateInDestination = destinationHashes.Contains(group.Key);
            for (var i = 0; i < orderedGroup.Count; i++)
            {
                var snapshot = orderedGroup[i];
                var isDuplicateInInbox = orderedGroup.Count > 1;
                items.Add(new ImportInboxItem(
                    snapshot.Path,
                    snapshot.FileName,
                    snapshot.Folder,
                    snapshot.SizeBytes,
                    FormatBytes(snapshot.SizeBytes),
                    snapshot.ModifiedUtc,
                    snapshot.Sha256,
                    isDuplicateInInbox,
                    isDuplicateInDestination,
                    i + 1,
                    orderedGroup.Count,
                    StatusFor(isDuplicateInInbox, isDuplicateInDestination, i + 1, orderedGroup.Count)));
            }
        }

        var orderedItems = items
            .OrderByDescending(item => item.IsDuplicateInDestination)
            .ThenByDescending(item => item.IsDuplicateInInbox)
            .ThenBy(item => item.FileName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new ImportInboxScanResult(
            orderedItems,
            snapshots.Count,
            failed,
            orderedItems.Count(item => item.IsDuplicateInInbox),
            orderedItems.Count(item => item.IsDuplicateInDestination));
    }

    public ImportInboxCommitResult Commit(
        IEnumerable<ImportInboxCommitRequest> requests,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);

        var imported = new List<ImportInboxCommitMove>();
        var failed = new List<ImportInboxFailure>();

        foreach (var request in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (string.IsNullOrWhiteSpace(request.SourcePath) || !File.Exists(request.SourcePath))
                {
                    failed.Add(new ImportInboxFailure(request.SourcePath, "Source file no longer exists."));
                    continue;
                }

                if (string.IsNullOrWhiteSpace(request.DestinationFolder))
                {
                    failed.Add(new ImportInboxFailure(request.SourcePath, "Choose a destination folder before importing."));
                    continue;
                }

                var destinationFolder = Path.GetFullPath(request.DestinationFolder);
                Directory.CreateDirectory(destinationFolder);
                var sourcePath = Path.GetFullPath(request.SourcePath);
                var fileName = Path.GetFileName(sourcePath);

                // Importing into the file's own folder applies edits in place;
                // checking after ResolveUniqueDestination would always see the
                // source itself as a collision and duplicate/rename it.
                if (SamePath(sourcePath, Path.Combine(destinationFolder, fileName)))
                {
                    var ownSidecars = FindSidecars(sourcePath, sourcePath).Select(plan => plan.SourcePath).ToList();
                    var sidecarRollback = CaptureSidecarRollbackStates(sourcePath, ownSidecars);
                    try
                    {
                        ApplyPostImportEdits(sourcePath, ownSidecars, request, isOnlyCopy: true);
                    }
                    catch
                    {
                        sidecarRollback.ForEach(RestoreSidecar);
                        throw;
                    }

                    imported.Add(new ImportInboxCommitMove(sourcePath, sourcePath, MovedOriginal: false));
                    continue;
                }

                var destinationPath = ResolveUniqueDestination(destinationFolder, sourcePath);
                var sidecars = FindSidecars(sourcePath, destinationPath);
                var transferred = new List<SidecarCompanionFiles.SidecarMovePlan>();
                var pictureTransferred = false;
                List<SidecarRollbackState> destinationSidecarRollback = [];
                try
                {
                    foreach (var sidecar in sidecars)
                    {
                        Transfer(sidecar.SourcePath, sidecar.DestinationPath, request.MoveOriginal);
                        transferred.Add(sidecar);
                    }

                    Transfer(sourcePath, destinationPath, request.MoveOriginal);
                    pictureTransferred = true;

                    var newSidecars = sidecars.Select(plan => plan.DestinationPath).ToList();
                    destinationSidecarRollback = CaptureSidecarRollbackStates(destinationPath, newSidecars);
                    ApplyPostImportEdits(destinationPath, newSidecars, request, isOnlyCopy: request.MoveOriginal);
                }
                catch (Exception ex)
                {
                    destinationSidecarRollback.ForEach(RestoreSidecar);
                    var recoveredPath = pictureTransferred
                        ? RollBackFailedTransfer(sourcePath, destinationPath, request.MoveOriginal)
                        : null;
                    RollBackSidecars(transferred, recoveredPath ?? sourcePath, request.MoveOriginal);
                    if (recoveredPath is not null)
                        throw new InvalidOperationException(
                            $"{ex.Message} The original file could not be returned to its source location and was recovered to \"{recoveredPath}\".",
                            ex);
                    throw;
                }

                imported.Add(new ImportInboxCommitMove(sourcePath, destinationPath, request.MoveOriginal));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException or InvalidOperationException or XmlException)
            {
                failed.Add(new ImportInboxFailure(request.SourcePath, ex.Message));
                Log.LogWarning(ex, "Import inbox commit failed for {Path}", request.SourcePath);
            }
        }

        return new ImportInboxCommitResult(imported, failed);
    }

    private static List<SidecarCompanionFiles.SidecarMovePlan> FindSidecars(string sourcePath, string destinationPath)
        => SidecarCompanionFiles.EnumerateMovePlans(sourcePath, destinationPath)
            .Where(plan => File.Exists(plan.SourcePath))
            .ToList();

    private static void Transfer(string sourcePath, string destinationPath, bool move)
    {
        if (move)
            File.Move(sourcePath, destinationPath);
        else
            File.Copy(sourcePath, destinationPath);
    }

    private static void RollBackSidecars(
        IEnumerable<SidecarCompanionFiles.SidecarMovePlan> transferred,
        string restoredPicturePath,
        bool moved)
    {
        foreach (var sidecar in transferred)
        {
            try
            {
                if (!moved)
                {
                    File.Delete(sidecar.DestinationPath);
                    continue;
                }

                // Goes next to the picture, which may have come back under another name.
                var isFullName = sidecar.DestinationPath.EndsWith(Path.GetExtension(restoredPicturePath) + ".xmp", StringComparison.OrdinalIgnoreCase);
                var target = isFullName ? restoredPicturePath + ".xmp" : Path.ChangeExtension(restoredPicturePath, ".xmp");
                File.Move(sidecar.DestinationPath, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
            {
                Log.LogWarning(ex, "Could not roll back the imported sidecar {Path}", sidecar.DestinationPath);
            }
        }
    }

    private void ApplyPostImportEdits(
        string destinationPath,
        IReadOnlyList<string> sidecarPaths,
        ImportInboxCommitRequest request,
        bool isOnlyCopy)
    {
        var tags = TagGraphService.ParseTagInput(request.TagsText);
        if (tags.Count > 0)
        {
            var exportResult = _tagGraph.ExportSidecarTags(destinationPath, tags, includeParents: true);
            if (!exportResult.Success)
                throw new InvalidOperationException(exportResult.Message);
        }

        if (request.Rating is not null)
            WriteRatingSidecar(destinationPath, Math.Clamp(request.Rating.Value, -1, 5));

        if (request.StripGps)
        {
            try
            {
                string? backupPath = null;
                var removed = MetadataEditService.StripGpsMetadata(
                    destinationPath,
                    isOnlyCopy ? () => backupPath = WritebackGuardService.EnsureBackup(destinationPath, _settings) : null);
                if (removed > 0 && isOnlyCopy)
                    _recoveryCenter.RecordWriteback(
                        destinationPath,
                        Images.Localization.Strings.MainGpsWriteback,
                        $"Removed the location from {Path.GetFileName(destinationPath)} during import.",
                        backupPath);

                foreach (var sidecarPath in sidecarPaths)
                    MetadataEditService.StripSidecarLocation(sidecarPath);
            }
            catch (InPlaceEditRefusedException ex)
            {
                // Honor the strip contract: location data that can't be removed stops the import
                // instead of coming along unnoticed.
                throw new InvalidOperationException("This file carries location metadata that Images cannot rewrite, so the import was not completed.", ex);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or NotSupportedException or InvalidOperationException or InvalidDataException or XmlException or MagickException)
            {
                Log.LogWarning(ex, "Could not strip GPS metadata from imported file {Path}", destinationPath);
                throw new InvalidOperationException("GPS metadata could not be checked and removed, so the import was not completed.", ex);
            }
        }
    }

    private static List<SidecarRollbackState> CaptureSidecarRollbackStates(string imagePath, IEnumerable<string> sidecarPaths)
        => sidecarPaths
            .Append(imagePath + ".xmp")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(CaptureSidecarRollbackState)
            .ToList();

    private static SidecarRollbackState CaptureSidecarRollbackState(string sidecarPath)
    {
        var sidecarInfo = new FileInfo(sidecarPath);
        if (!sidecarInfo.Exists)
            return new SidecarRollbackState(sidecarPath, null);

        if (sidecarInfo.Length > MaxSidecarRollbackBytes)
            throw new InvalidOperationException(
                $"Existing sidecar is {FormatBytes(sidecarInfo.Length)}, which exceeds the {FormatBytes(MaxSidecarRollbackBytes)} rollback snapshot limit.");

        return new SidecarRollbackState(sidecarPath, File.ReadAllBytes(sidecarPath));
    }

    /// <summary>
    /// Reverses a failed transfer. Returns the recovery sibling path when a moved original could
    /// not be returned to its original source location (because the source slot was re-occupied)
    /// and had to be restored under a unique sibling name; otherwise returns null. The moved
    /// original is never left stranded at the import destination.
    /// </summary>
    private static string? RollBackFailedTransfer(
        string sourcePath,
        string destinationPath,
        bool movedOriginal)
    {
        try
        {
            if (!File.Exists(destinationPath))
                return null;

            if (movedOriginal)
            {
                if (!File.Exists(sourcePath))
                {
                    File.Move(destinationPath, sourcePath);
                    return null;
                }

                // The source slot was re-occupied while the import was in flight. Never abandon
                // the moved original at the destination — restore it to a unique sibling of the
                // source and report where it landed so the failure is recoverable.
                var recoveryPath = ResolveRecoverySiblingPath(sourcePath);
                File.Move(destinationPath, recoveryPath);
                return recoveryPath;
            }

            File.Delete(destinationPath);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            Log.LogWarning(ex, "Could not roll back failed import from {SourcePath} to {DestinationPath}", sourcePath, destinationPath);
            return null;
        }
    }

    internal static string? RollBackMovedOriginalForTests(string sourcePath, string destinationPath)
        => RollBackFailedTransfer(sourcePath, destinationPath, movedOriginal: true);

    private static string ResolveRecoverySiblingPath(string sourcePath)
    {
        var directory = Path.GetDirectoryName(sourcePath) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(sourcePath);
        var extension = Path.GetExtension(sourcePath);
        for (var attempt = 1; attempt < int.MaxValue; attempt++)
        {
            var suffix = attempt == 1 ? " (recovered)" : $" (recovered {attempt})";
            var candidate = Path.Combine(directory, stem + suffix + extension);
            if (!File.Exists(candidate))
                return candidate;
        }

        // Astronomically unreachable; fall back to a GUID-tagged sibling.
        return Path.Combine(directory, $"{stem} (recovered {Guid.NewGuid():N}){extension}");
    }

    private static void RestoreSidecar(SidecarRollbackState state)
    {
        try
        {
            if (state.Contents is null)
            {
                if (File.Exists(state.Path))
                    File.Delete(state.Path);
                return;
            }

            File.WriteAllBytes(state.Path, state.Contents);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            Log.LogWarning(ex, "Could not restore import sidecar rollback state for {Path}", state.Path);
        }
    }

    private static List<string> CollectSupportedFiles(
        IEnumerable<string> roots,
        ref int failed,
        CancellationToken cancellationToken)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Where(root => !string.IsNullOrWhiteSpace(root)))
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var fullRoot = Path.GetFullPath(root);
                if (File.Exists(fullRoot))
                {
                    if (SupportedImageFormats.IsSupported(fullRoot))
                        files.Add(fullRoot);
                    continue;
                }

                if (!Directory.Exists(fullRoot))
                {
                    failed++;
                    continue;
                }

                var pending = new Stack<string>();
                pending.Push(fullRoot);

                while (pending.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var directory = pending.Pop();

                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(directory))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (SupportedImageFormats.IsSupported(file))
                                files.Add(Path.GetFullPath(file));
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
                    {
                        failed++;
                        Log.LogDebug(ex, "Could not enumerate import inbox files under {Path}", directory);
                    }

                    try
                    {
                        foreach (var child in Directory.EnumerateDirectories(directory))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            try
                            {
                                var attributes = File.GetAttributes(child);
                                if ((attributes & FileAttributes.ReparsePoint) != 0)
                                    continue;
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
                            {
                                failed++;
                                Log.LogDebug(ex, "Could not inspect import inbox child directory {Path}", child);
                                continue;
                            }

                            pending.Push(child);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
                    {
                        failed++;
                        Log.LogDebug(ex, "Could not enumerate import inbox directories under {Path}", directory);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
            {
                failed++;
                Log.LogDebug(ex, "Could not enumerate import inbox root {Path}", root);
            }
        }

        return files.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static HashSet<string> HashDestination(string? destinationFolder, CancellationToken cancellationToken)
    {
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(destinationFolder))
            return hashes;

        try
        {
            var folder = Path.GetFullPath(destinationFolder);
            if (!Directory.Exists(folder))
                return hashes;

            var pending = new Stack<string>();
            pending.Push(folder);

            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var directory = pending.Pop();

                try
                {
                    foreach (var file in Directory.EnumerateFiles(directory))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!SupportedImageFormats.IsSupported(file))
                            continue;

                        try
                        {
                            hashes.Add(ComputeSha256(file, cancellationToken));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
                        {
                            Log.LogDebug(ex, "Could not hash destination library file {Path}", file);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
                {
                    Log.LogDebug(ex, "Could not enumerate destination library files under {Path}", directory);
                }

                try
                {
                    foreach (var child in Directory.EnumerateDirectories(directory))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            var attributes = File.GetAttributes(child);
                            if ((attributes & FileAttributes.ReparsePoint) != 0)
                                continue;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
                        {
                            Log.LogDebug(ex, "Could not inspect destination library child directory {Path}", child);
                            continue;
                        }

                        pending.Push(child);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
                {
                    Log.LogDebug(ex, "Could not enumerate destination library directories under {Path}", directory);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            Log.LogDebug(ex, "Could not scan destination library {Path}", destinationFolder);
        }

        return hashes;
    }

    private static string ComputeSha256(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string ResolveUniqueDestination(string folder, string sourcePath)
    {
        var stem = Path.GetFileNameWithoutExtension(sourcePath);
        var extension = Path.GetExtension(sourcePath);

        for (var attempt = 0; attempt < 10_000; attempt++)
        {
            var candidateName = attempt == 0
                ? stem + extension
                : string.Create(CultureInfo.InvariantCulture, $"{stem} ({attempt + 1}){extension}");
            var candidate = Path.Combine(folder, candidateName);
            if (!File.Exists(candidate) && FindSidecars(sourcePath, candidate).All(plan => !File.Exists(plan.DestinationPath)))
                return candidate;
        }

        return Path.Combine(folder, stem + "-" + Guid.NewGuid().ToString("N")[..8] + extension);
    }

    private static bool SamePath(string left, string right)
        => string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static string StatusFor(
        bool isDuplicateInInbox,
        bool isDuplicateInDestination,
        int ordinal,
        int duplicateCount)
    {
        if (isDuplicateInDestination)
            return isDuplicateInInbox
                ? $"Already in destination; duplicate {ordinal}/{duplicateCount} in inbox"
                : "Already in destination";
        if (isDuplicateInInbox)
            return ordinal == 1
                ? $"First copy of {duplicateCount} inbox duplicates"
                : $"Duplicate {ordinal}/{duplicateCount} in inbox";
        return "Ready to import";
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes} B"
            : $"{value:0.#} {units[unit]}";
    }

    private static void WriteRatingSidecar(string imagePath, int rating)
    {
        var sidecarPath = imagePath + ".xmp";
        XNamespace x = "adobe:ns:meta/";
        XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        XNamespace xmp = "http://ns.adobe.com/xap/1.0/";

        XDocument document;
        if (File.Exists(sidecarPath))
        {
            document = BoundedXmlReader.Load(sidecarPath, LoadOptions.None);
        }
        else
        {
            document = new XDocument(
                new XElement(
                    x + "xmpmeta",
                    new XAttribute(XNamespace.Xmlns + "x", x.NamespaceName),
                    new XElement(
                        rdf + "RDF",
                        new XAttribute(XNamespace.Xmlns + "rdf", rdf.NamespaceName),
                        new XAttribute(XNamespace.Xmlns + "xmp", xmp.NamespaceName),
                        new XElement(rdf + "Description"))));
        }

        var rdfRoot = document.Descendants().FirstOrDefault(
            element => element.Name.LocalName.Equals("RDF", StringComparison.OrdinalIgnoreCase));
        if (rdfRoot is null)
        {
            rdfRoot = new XElement(
                rdf + "RDF",
                new XAttribute(XNamespace.Xmlns + "rdf", rdf.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "xmp", xmp.NamespaceName));
            document.Root?.Add(rdfRoot);
        }

        var description = rdfRoot.Elements().FirstOrDefault(
            element => element.Name.LocalName.Equals("Description", StringComparison.OrdinalIgnoreCase));
        if (description is null)
        {
            description = new XElement(rdf + "Description");
            rdfRoot.Add(description);
        }

        description.SetAttributeValue(xmp + "Rating", rating.ToString(CultureInfo.InvariantCulture));
        SidecarWriter.SaveAtomically(document, sidecarPath);
    }

    private sealed record ImportSnapshot(
        string Path,
        string FileName,
        string Folder,
        long SizeBytes,
        DateTimeOffset ModifiedUtc,
        string Sha256);

    private sealed record SidecarRollbackState(string Path, byte[]? Contents);
}
