using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Security;
using System.Text;
using System.Xml;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

public enum DuplicateCleanupFindingKind
{
    ExactDuplicate,
    SimilarImage
}

public sealed record DuplicateCleanupCandidate(
    string Path,
    string FileName,
    string Folder,
    long SizeBytes,
    string SizeText,
    string Sha256,
    ulong? PerceptualHash,
    bool IsReference)
{
    public bool HasPerceptualHash => PerceptualHash.HasValue;
    public string ReferenceText => IsReference ? Strings.DuplicateCleanupReferenceFolderText : Strings.DuplicateCleanupScanFolderText;
    public string ShortHash => Sha256.Length > 12 ? Sha256[..12] : Sha256;

    /// <summary>The file as the scan saw it, so a cleanup can tell when it was replaced since.</summary>
    public RecoveryFileIdentity? Identity { get; init; }

    public DuplicateFileFacts Facts { get; init; } = DuplicateFileFacts.Unknown;
    public DuplicateMetadata Sidecar { get; init; } = DuplicateMetadata.Empty;
}

public sealed record DuplicateCleanupFinding(
    DuplicateCleanupFindingKind Kind,
    IReadOnlyList<DuplicateCleanupCandidate> Candidates,
    int Distance,
    int MaxDistance)
{
    public DuplicateCleanupCandidate? PrimaryCandidate => Candidates.Count > 0 ? Candidates[0] : null;
    public DuplicateCleanupCandidate? SecondaryCandidate => Candidates.Count > 1 ? Candidates[1] : null;
    public IReadOnlyList<DuplicateCleanupCandidate> ExtraCandidates => Candidates.Skip(1).ToArray();
    public int CandidateCount => Candidates.Count;

    public string Title => Kind == DuplicateCleanupFindingKind.ExactDuplicate
        ? Strings.FormatPlural("DuplicateCleanupExactGroupTitleFormat", Candidates.Count)
        : Strings.Format(nameof(Strings.DuplicateCleanupSimilarTitleFormat), Distance, MaxDistance);

    public override string ToString() => $"{Title}, {Summary}";

    public string Summary
    {
        get
        {
            if (Candidates.Count == 0)
                return Strings.DuplicateCleanupNoFiles;

            var referenceCount = Candidates.Count(candidate => candidate.IsReference);
            var size = Candidates[0].SizeText;
            var root = referenceCount > 0
                ? Strings.FormatPlural("DuplicateCleanupReferenceCandidatesFormat", referenceCount)
                : Strings.DuplicateCleanupNoReferenceCandidate;

            return Kind == DuplicateCleanupFindingKind.ExactDuplicate
                ? Strings.Format(nameof(Strings.DuplicateCleanupExactSummaryFormat), size, root)
                : Candidates.Count > 1
                    ? Strings.Format(nameof(Strings.DuplicateCleanupPairSummaryFormat), Candidates[0].FileName, Candidates[1].FileName, root)
                    : $"{Candidates[0].FileName} - {root}";
        }
    }

    public string ActionSummary => ExtraCandidates.Count == 1
        ? Strings.Format(nameof(Strings.DuplicateCleanupExtraCandidateFormat), ExtraCandidates[0].FileName)
        : Strings.Format(nameof(Strings.DuplicateCleanupExtraCandidatesFormat), ExtraCandidates.Count);
}

public sealed record DuplicateCleanupScanResult(
    IReadOnlyList<DuplicateCleanupFinding> Findings,
    int FileCount,
    int FailedCount,
    int ExactGroupCount,
    int SimilarPairCount)
{
    public bool HasFindings => Findings.Count > 0;

    /// <summary>Online-only files the scan didn't download to compare.</summary>
    public int LeftInCloudCount { get; init; }
}

public sealed record DuplicateCleanupMoveResult(
    string SourcePath,
    string DestinationPath,
    IReadOnlyList<RecoverySidecarMove> Sidecars);

public sealed record DuplicateCleanupFailure(string Path, string Error);

/// <summary>
/// One file to remove and the file it duplicates. <paramref name="LossAccepted"/> is set when someone
/// chose the file by hand although it holds metadata the kept file doesn't have.
/// </summary>
public sealed record DuplicateCleanupRemoval(
    DuplicateCleanupCandidate Keep,
    DuplicateCleanupCandidate Remove,
    DuplicateKeepRuleKind? DecidedBy,
    bool LossAccepted = false);

public sealed record DuplicateCleanupHeldBack(DuplicateCleanupCandidate File, string Reason);

/// <summary>What a cleanup of every group would do, worked out before anything moves.</summary>
public sealed record DuplicateCleanupPlan(
    IReadOnlyList<DuplicateCleanupRemoval> Removals,
    IReadOnlyList<DuplicateCleanupHeldBack> HeldBack)
{
    /// <summary>How many files a rule would remove. Null counts the ones only the name decided.</summary>
    public int CountDecidedBy(DuplicateKeepRuleKind? rule) => Removals.Count(removal => removal.DecidedBy == rule);
}

public sealed record DuplicateCleanupRecycleResult(
    IReadOnlyList<string> Recycled,
    int QuarantinedCount,
    int FailedCount,
    bool IsCanceled,
    IReadOnlyList<string> RemovedPaths,
    IReadOnlyList<SidecarChange> Inherited);

public sealed record DuplicateCleanupQuarantineResult(
    bool IsAvailable,
    string? BatchDirectory,
    IReadOnlyList<DuplicateCleanupMoveResult> Moved,
    IReadOnlyList<DuplicateCleanupFailure> Failed)
{
    /// <summary>The sidecars that took over ratings and keywords, in the order they changed.</summary>
    public IReadOnlyList<SidecarChange> Inherited { get; init; } = [];

    public int MovedCount => Moved.Count;
    public int FailedCount => Failed.Count;
}

public sealed class DuplicateCleanupService
{
    private const int MaxSimilarPairFindings = 1000;
    private readonly Func<string?> _getQuarantineRoot;

    public DuplicateCleanupService(Func<string?>? getQuarantineRoot = null)
    {
        _getQuarantineRoot = getQuarantineRoot ?? (() => AppStorage.TryGetAppDirectory("quarantine"));
    }

    public DuplicateCleanupScanResult Scan(
        IEnumerable<string> scanRoots,
        IEnumerable<string>? referenceRoots = null,
        int similarityThreshold = 6,
        CancellationToken cancellationToken = default,
        IReadOnlyList<DuplicateKeepRule>? keepRules = null)
    {
        ArgumentNullException.ThrowIfNull(scanRoots);

        var threshold = Math.Clamp(similarityThreshold, 0, 64);
        var failures = 0;
        var leftInCloud = 0;
        var references = NormalizeReferenceRoots(referenceRoots);
        var paths = CollectCandidateFiles(scanRoots, ref failures, cancellationToken);
        var candidates = new List<DuplicateCleanupCandidate>(paths.Count);

        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length <= 0)
                {
                    failures++;
                    continue;
                }

                if (CloudFileState.IsOnlineOnly(path))
                {
                    leftInCloud++;
                    continue;
                }

                var sha256 = ComputeSha256(path, cancellationToken);
                candidates.Add(new DuplicateCleanupCandidate(
                    System.IO.Path.GetFullPath(path),
                    info.Name,
                    info.DirectoryName ?? string.Empty,
                    info.Length,
                    FormatBytes(info.Length),
                    sha256,
                    null,
                    IsUnderReferenceRoot(info.FullName, references))
                {
                    Identity = new RecoveryFileIdentity(info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero))
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
            {
                failures++;
            }
        }

        // A held document or archive still participates in the exact match by content.
        foreach (var batch in Enumerable.Range(0, candidates.Count).Chunk(DecodeHostProtocol.MaxBatch))
        {
            var hashes = ViewDecoder.ReadBatch(batch.Select(i => new BrowseFile(candidates[i].Path, BrowseRead.Hash)).ToArray(), cancellationToken);
            for (var i = 0; i < batch.Length; i++)
            {
                var index = batch[i];
                if (hashes[i].PerceptualHash is { } hash)
                    candidates[index] = candidates[index] with { PerceptualHash = hash };
                else if (hashes[i].HeldType is null)
                    failures++;
            }
        }

        var exactFindings = BuildExactFindings(candidates);
        var similarFindings = BuildSimilarFindings(candidates, threshold);
        var findings = ApplyKeepRules(
                ReadFacts([.. exactFindings, .. similarFindings], cancellationToken),
                keepRules ?? DuplicateKeepRules.Default)
            .OrderBy(finding => finding.Kind == DuplicateCleanupFindingKind.ExactDuplicate ? 0 : 1)
            .ThenBy(finding => finding.Distance)
            .ThenByDescending(finding => finding.Candidates.Count)
            .ThenBy(finding => finding.PrimaryCandidate?.FileName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(finding => finding.SecondaryCandidate?.FileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new DuplicateCleanupScanResult(
            findings,
            candidates.Count,
            failures,
            exactFindings.Count,
            similarFindings.Count)
        {
            LeftInCloudCount = leftInCloud
        };
    }

    /// <summary>Puts the file to keep first in every group.</summary>
    public static IReadOnlyList<DuplicateCleanupFinding> ApplyKeepRules(
        IEnumerable<DuplicateCleanupFinding> findings,
        IReadOnlyList<DuplicateKeepRule> rules)
        => findings
            .Select(finding => finding with { Candidates = DuplicateKeepRules.Sort(finding.Candidates, rules) })
            .ToArray();

    /// <summary>
    /// Works out what a cleanup of all <paramref name="findings"/> would remove. A file is removed at
    /// most once, and the file kept for one group is never removed by another.
    /// </summary>
    public static DuplicateCleanupPlan BuildPlan(
        IEnumerable<DuplicateCleanupFinding> findings,
        IReadOnlyList<DuplicateKeepRule> rules,
        bool includeSimilar)
    {
        var removals = new List<DuplicateCleanupRemoval>();
        var heldBack = new List<DuplicateCleanupHeldBack>();
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var finding in findings
                     .Where(finding => includeSimilar || finding.Kind == DuplicateCleanupFindingKind.ExactDuplicate)
                     .OrderBy(finding => finding.Distance))
        {
            var candidates = DuplicateKeepRules.Sort(
                finding.Candidates.Where(candidate => !removed.Contains(candidate.Path)),
                rules);
            foreach (var extra in candidates.Skip(1))
            {
                var reason = kept.Contains(extra.Path)
                    ? Strings.DuplicateCleanupHeldKeptElsewhere
                    : DescribeLoss(candidates[0], extra);
                if (reason is not null)
                {
                    heldBack.Add(new DuplicateCleanupHeldBack(extra, reason));
                    continue;
                }

                removals.Add(new DuplicateCleanupRemoval(
                    candidates[0],
                    extra,
                    DuplicateKeepRules.FindDecidingRule(candidates[0], extra, rules)));
                removed.Add(extra.Path);
                kept.Add(candidates[0].Path);
            }
        }

        return new DuplicateCleanupPlan(
            removals,
            heldBack
                .Where(held => !removed.Contains(held.File.Path))
                .DistinctBy(held => held.File.Path, StringComparer.OrdinalIgnoreCase)
                .ToArray());
    }

    /// <summary>
    /// Says what would be lost with <paramref name="extra"/>, or returns null when the kept file has it
    /// all. Rating and keywords don't count, because the kept file takes them over.
    /// </summary>
    public static string? DescribeLoss(DuplicateCleanupCandidate keep, DuplicateCleanupCandidate extra)
    {
        var isSameContent = keep.Sha256.Equals(extra.Sha256, StringComparison.OrdinalIgnoreCase);
        if (!extra.Sidecar.IsReadable || (!isSameContent && !extra.Facts.Metadata.IsReadable))
            return Strings.DuplicateCleanupHeldUnreadable;

        if (!isSameContent && extra.Facts.ColorProfile is { } profile && profile != keep.Facts.ColorProfile)
            return Strings.Format(nameof(Strings.DuplicateCleanupHeldColorProfileFormat), profile);

        var missing = (isSameContent ? extra.Sidecar.Fields : extra.Facts.Metadata.Fields.Concat(extra.Sidecar.Fields))
            .Except(keep.Facts.Metadata.Fields)
            .Except(keep.Sidecar.Fields)
            .Select(field => field[(field.LastIndexOf('}') + 1)..])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (missing.Length == 0)
            return null;

        const int shown = 3;
        var names = string.Join(", ", missing.Take(shown));
        return Strings.Format(
            nameof(Strings.DuplicateCleanupHeldMetadataFormat),
            missing.Length > shown
                ? Strings.Format(nameof(Strings.DuplicateCleanupHeldMoreFormat), names, missing.Length - shown)
                : names);
    }

    /// <summary>
    /// Moves the extra files to quarantine. The kept file first takes over the rating and keywords of
    /// each one, and a file that changed since the scan stays where it is.
    /// </summary>
    public DuplicateCleanupQuarantineResult Quarantine(IReadOnlyList<DuplicateCleanupRemoval> removals)
    {
        ArgumentNullException.ThrowIfNull(removals);

        if (CreateBatchDirectory() is not { } batch)
            return new DuplicateCleanupQuarantineResult(IsAvailable: false, BatchDirectory: null, Moved: [], Failed: []);

        var moved = new List<DuplicateCleanupMoveResult>();
        var failed = new List<DuplicateCleanupFailure>();
        var inherited = new List<SidecarChange>();
        foreach (var removal in removals)
        {
            var error = Remove(removal, () => batch, inherited, path =>
            {
                moved.Add(MoveIntoBatch(path, batch));
                return true;
            });
            if (error is not null)
                failed.Add(new DuplicateCleanupFailure(removal.Remove.Path, error));
        }

        WriteManifest(batch, moved, failed);
        return new DuplicateCleanupQuarantineResult(true, batch, moved, failed) { Inherited = inherited };
    }

    /// <summary>
    /// The same as <see cref="Quarantine(IReadOnlyList{DuplicateCleanupRemoval})"/>, with
    /// <paramref name="delete"/> sending each file to the Recycle Bin. Stops when it is canceled.
    /// </summary>
    public DuplicateCleanupRecycleResult Recycle(
        IReadOnlyList<DuplicateCleanupRemoval> removals,
        Func<string, RecycleBinDeleteResult> delete)
    {
        ArgumentNullException.ThrowIfNull(delete);
        return Recycle(removals, paths => paths.Select(delete).ToArray(), chunkSize: 1);
    }

    /// <summary>
    /// Checks and prepares <paramref name="chunkSize"/> removals at a time, then hands their files
    /// to <paramref name="deleteMany"/> together (one shell call for the lot). A file that didn't go
    /// gets its keeper's sidecar put back. Stops after a chunk with a canceled file, or between
    /// chunks when <paramref name="cancellationToken"/> is canceled.
    /// </summary>
    /// <param name="progress">Told how many removals are done after each chunk.</param>
    public DuplicateCleanupRecycleResult Recycle(
        IReadOnlyList<DuplicateCleanupRemoval> removals,
        Func<IReadOnlyList<string>, IReadOnlyList<RecycleBinDeleteResult>> deleteMany,
        int chunkSize = RecycleBinDeleteService.ChunkSize,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(removals);
        ArgumentNullException.ThrowIfNull(deleteMany);

        string? batch = null;
        var recycled = new List<string>();
        var quarantined = new List<string>();
        var inherited = new List<SidecarChange>();
        var failed = 0;
        var isCanceled = false;
        var done = 0;
        foreach (var chunk in removals.Chunk(Math.Max(1, chunkSize)))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                isCanceled = true;
                break;
            }

            var prepared = new List<(string Path, SidecarChange? Change)>();
            foreach (var removal in chunk)
            {
                var (error, path, change) = Prepare(removal, () => batch ??= CreateBatchDirectory());
                if (error is not null)
                    failed++;
                else
                    prepared.Add((path!, change));
            }

            var results = prepared.Count == 0 ? Array.Empty<RecycleBinDeleteResult>() : deleteMany(prepared.Select(item => item.Path).ToArray());
            for (var i = 0; i < prepared.Count; i++)
            {
                var (path, change) = prepared[i];
                var status = i < results.Count ? results[i].Status : RecycleBinDeleteStatus.Failed;
                switch (status)
                {
                    case RecycleBinDeleteStatus.Deleted:
                        recycled.Add(path);
                        break;
                    case RecycleBinDeleteStatus.Quarantined:
                        quarantined.Add(path);
                        break;
                    case RecycleBinDeleteStatus.Canceled:
                        isCanceled = true;
                        break;
                    default:
                        failed++;
                        break;
                }

                Settle(change, status is RecycleBinDeleteStatus.Deleted or RecycleBinDeleteStatus.Quarantined, inherited);
            }

            done += chunk.Length;
            progress?.Report(done);
            if (isCanceled)
                break;
        }

        return new DuplicateCleanupRecycleResult(recycled, quarantined.Count, failed, isCanceled, [.. recycled, .. quarantined], inherited);
    }

    /// <summary>
    /// Writes a cleanup to the recovery log as one group, so one undo brings all of it back. Returns
    /// the id of the group.
    /// </summary>
    public static string Record(DuplicateCleanupQuarantineResult result, RecoveryCenterService recoveryCenter)
    {
        var batchId = RecordInherited(result.Inherited, recoveryCenter);
        foreach (var moved in result.Moved)
        {
            recoveryCenter.RecordQuarantine(
                moved.SourcePath,
                moved.DestinationPath,
                Strings.DuplicateCleanupQuarantineRecoveryReason,
                Strings.Format(nameof(Strings.DuplicateCleanupQuarantineRecoveryDetailFormat), System.IO.Path.GetFileName(moved.SourcePath), System.IO.Path.GetFileName(result.BatchDirectory ?? string.Empty)),
                moved.Sidecars,
                batchId);
        }

        return batchId;
    }

    /// <summary>
    /// Writes only the changed sidecars, for a cleanup whose files went to the Recycle Bin. Pass
    /// <paramref name="batchId"/> to group them with the Recycle Bin records of the same cleanup.
    /// </summary>
    public static string RecordInherited(IReadOnlyList<SidecarChange> inherited, RecoveryCenterService recoveryCenter, string? batchId = null)
    {
        batchId ??= Guid.NewGuid().ToString("N");
        foreach (var change in inherited)
        {
            var detail = Strings.Format(nameof(Strings.DuplicateCleanupInheritedRecoveryDetailFormat), System.IO.Path.GetFileName(change.SidecarPath));
            if (change.BackupPath is null)
                recoveryCenter.RecordCreatedFile(change.SidecarPath, Strings.DuplicateCleanupInheritedRecoveryReason, detail, batchId);
            else
                recoveryCenter.RecordWriteback(change.SidecarPath, Strings.DuplicateCleanupInheritedRecoveryReason, detail, change.BackupPath, batchId);
        }

        return batchId;
    }

    /// <summary>Returns why the file stayed, or null. <paramref name="remove"/> returns false when it chose to leave it.</summary>
    private static string? Remove(
        DuplicateCleanupRemoval removal,
        Func<string?> getBatch,
        List<SidecarChange> inherited,
        Func<string, bool> remove)
    {
        var (error, path, change) = Prepare(removal, getBatch);
        if (error is not null)
            return error;

        var removed = false;
        try
        {
            removed = remove(path!);
            return null;
        }
        catch (Exception ex) when (IsRemovalFailure(ex))
        {
            return ex.Message;
        }
        finally
        {
            Settle(change, removed, inherited);
        }
    }

    /// <summary>
    /// Checks a removal is still as scanned and hands the extra's metadata to the keeper's sidecar.
    /// Returns why the file has to stay, or the extra's path and the sidecar change to settle once
    /// it is known whether the file went.
    /// </summary>
    private static (string? Error, string? Path, SidecarChange? Change) Prepare(DuplicateCleanupRemoval removal, Func<string?> getBatch)
    {
        try
        {
            if (!IsAsScanned(removal.Keep))
                return (Strings.DuplicateCleanupKeepFileChanged, null, null);
            if (!IsAsScanned(removal.Remove))
                return (Strings.DuplicateCleanupExtraFileChanged, null, null);

            var keep = removal.Keep with { Sidecar = DuplicateFileFactsReader.ReadSidecars(removal.Keep.Path) };
            var extra = removal.Remove with { Sidecar = DuplicateFileFactsReader.ReadSidecars(removal.Remove.Path) };
            if (!removal.LossAccepted && DescribeLoss(keep, extra) is { } loss)
                return (loss, null, null);

            var change = SidecarInheritance.Apply(
                keep.Path,
                DuplicateMetadata.Combine(keep.Facts.Metadata, keep.Sidecar),
                DuplicateMetadata.Combine(extra.Facts.Metadata, extra.Sidecar),
                getBatch);
            return (null, extra.Path, change);
        }
        catch (Exception ex) when (IsRemovalFailure(ex))
        {
            return (ex.Message, null, null);
        }
    }

    /// <summary>Keeps the keeper's new sidecar when the extra went, otherwise puts the old one back.</summary>
    private static void Settle(SidecarChange? change, bool removed, List<SidecarChange> inherited)
    {
        if (change is null)
            return;
        // A sidecar that couldn't be put back is recorded, so the undo can do it later.
        if (removed || !SidecarInheritance.TryUndo(change))
            inherited.Add(change);
    }

    private static bool IsRemovalFailure(Exception ex)
        => ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or InvalidDataException or XmlException;

    private static bool IsAsScanned(DuplicateCleanupCandidate candidate)
        => RecoveryFileIdentity.TryRead(candidate.Path) is { } current &&
           (candidate.Identity is null || candidate.Identity.Matches(current));

    /// <summary>A new dated folder under the quarantine, or null when there is no quarantine storage.</summary>
    internal string? CreateBatchDirectory()
    {
        var root = _getQuarantineRoot();
        if (string.IsNullOrWhiteSpace(root))
            return null;

        var batch = System.IO.Path.Combine(
            root,
            DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(batch);
        return batch;
    }

    private static DuplicateCleanupMoveResult MoveIntoBatch(string path, string batch)
    {
        var destination = ResolveUniqueDestination(batch, System.IO.Path.GetFileName(path));
        CompleteFileMove.Move(path, destination);
        var sidecars = SidecarCompanionFiles.TryMoveAlongside(path, destination);
        return new DuplicateCleanupMoveResult(path, destination, sidecars);
    }

    public DuplicateCleanupQuarantineResult Quarantine(
        IEnumerable<string> paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);

        if (CreateBatchDirectory() is not { } batch)
        {
            return new DuplicateCleanupQuarantineResult(
                IsAvailable: false,
                BatchDirectory: null,
                Moved: [],
                Failed: []);
        }

        var moved = new List<DuplicateCleanupMoveResult>();
        var failed = new List<DuplicateCleanupFailure>();

        foreach (var path in paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (!File.Exists(path))
                {
                    failed.Add(new DuplicateCleanupFailure(path, Strings.DuplicateCleanupFileMissing));
                    continue;
                }

                moved.Add(MoveIntoBatch(path, batch));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                failed.Add(new DuplicateCleanupFailure(path, ex.Message));
            }
        }

        WriteManifest(batch, moved, failed);
        return new DuplicateCleanupQuarantineResult(true, batch, moved, failed);
    }

    public static int HammingDistance(ulong left, ulong right)
        => BitOperations.PopCount(left ^ right);

    private static IReadOnlyList<DuplicateCleanupFinding> BuildExactFindings(IReadOnlyList<DuplicateCleanupCandidate> candidates)
        => candidates
            .GroupBy(candidate => candidate.Sha256, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => new DuplicateCleanupFinding(
                DuplicateCleanupFindingKind.ExactDuplicate,
                group.ToArray(),
                Distance: 0,
                MaxDistance: 0))
            .ToArray();

    private static IReadOnlyList<DuplicateCleanupFinding> BuildSimilarFindings(
        IReadOnlyList<DuplicateCleanupCandidate> candidates,
        int threshold)
    {
        var findings = new List<DuplicateCleanupFinding>();
        var tree = new PerceptualHashTree();

        foreach (var candidate in candidates
                     .Where(candidate => candidate.PerceptualHash.HasValue)
                     .OrderBy(candidate => candidate.FileName, StringComparer.OrdinalIgnoreCase))
        {
            var hash = candidate.PerceptualHash!.Value;
            foreach (var match in tree.FindWithin(hash, threshold))
            {
                if (match.Candidate.Sha256.Equals(candidate.Sha256, StringComparison.OrdinalIgnoreCase))
                    continue;

                findings.Add(new DuplicateCleanupFinding(
                    DuplicateCleanupFindingKind.SimilarImage,
                    [match.Candidate, candidate],
                    match.Distance,
                    threshold));

                if (findings.Count >= MaxSimilarPairFindings)
                    return findings;
            }

            tree.Add(candidate, hash);
        }

        return findings;
    }

    /// <summary>Reads what the rules compare, but only for files that are in a group. Exact copies are read once.</summary>
    private static IReadOnlyList<DuplicateCleanupFinding> ReadFacts(
        IReadOnlyList<DuplicateCleanupFinding> findings,
        CancellationToken cancellationToken)
    {
        var factsByContent = new Dictionary<string, DuplicateFileFacts>(StringComparer.OrdinalIgnoreCase);
        var byPath = new Dictionary<string, DuplicateCleanupCandidate>(StringComparer.OrdinalIgnoreCase);
        var distinct = findings.SelectMany(finding => finding.Candidates)
            .DistinctBy(candidate => candidate.Sha256, StringComparer.OrdinalIgnoreCase);
        foreach (var batch in distinct.Chunk(DecodeHostProtocol.MaxBatch))
        {
            var facts = ViewDecoder.ReadBatch(batch.Select(c => new BrowseFile(c.Path, BrowseRead.Duplicate)).ToArray(), cancellationToken);
            for (var i = 0; i < batch.Length; i++)
                factsByContent[batch[i].Sha256] = facts[i].Duplicate?.ToFacts() ?? DuplicateFileFacts.Unknown;
        }

        DuplicateCleanupCandidate Read(DuplicateCleanupCandidate candidate)
        {
            if (byPath.TryGetValue(candidate.Path, out var known))
                return known;

            cancellationToken.ThrowIfCancellationRequested();
            return byPath[candidate.Path] = candidate with
            {
                Facts = factsByContent[candidate.Sha256],
                Sidecar = DuplicateFileFactsReader.ReadSidecars(candidate.Path)
            };
        }

        return findings
            .Select(finding => finding with { Candidates = finding.Candidates.Select(Read).ToArray() })
            .ToArray();
    }

    private static List<string> CollectCandidateFiles(
        IEnumerable<string> scanRoots,
        ref int failures,
        CancellationToken cancellationToken)
    {
        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in scanRoots.Where(root => !string.IsNullOrWhiteSpace(root)))
        {
            cancellationToken.ThrowIfCancellationRequested();

            string fullRoot;
            try
            {
                fullRoot = System.IO.Path.GetFullPath(root);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or SecurityException)
            {
                failures++;
                continue;
            }

            if (File.Exists(fullRoot))
            {
                AddCandidateFile(fullRoot, files, seen);
                continue;
            }

            if (!Directory.Exists(fullRoot))
            {
                failures++;
                continue;
            }

            CollectDirectoryFiles(fullRoot, files, seen, ref failures, cancellationToken);
        }

        return files;
    }

    private static void CollectDirectoryFiles(
        string root,
        List<string> files,
        HashSet<string> seen,
        ref int failures,
        CancellationToken cancellationToken)
    {
        var unreadable = 0;
        foreach (var file in FolderWalker.EnumerateFiles(root, (_, _) => unreadable++))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddCandidateFile(file, files, seen);
        }

        failures += unreadable;
    }

    private static void AddCandidateFile(string path, List<string> files, HashSet<string> seen)
    {
        if (!SupportedImageFormats.IsSupported(path) || SupportedImageFormats.IsArchive(path))
            return;

        var fullPath = System.IO.Path.GetFullPath(path);
        if (seen.Add(fullPath))
            files.Add(fullPath);
    }

    private static string ComputeSha256(string path, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read == 0)
                break;

            hash.AppendData(buffer, 0, read);
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static IReadOnlyList<string> NormalizeReferenceRoots(IEnumerable<string>? referenceRoots)
    {
        if (referenceRoots is null)
            return [];

        return referenceRoots
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(TryNormalizeReferenceRoot)
            .Where(root => root is not null)
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string? TryNormalizeReferenceRoot(string root)
    {
        try
        {
            var full = System.IO.Path.GetFullPath(root);
            if (File.Exists(full))
                full = System.IO.Path.GetDirectoryName(full) ?? full;

            if (!Directory.Exists(full))
                return null;

            return EnsureTrailingSeparator(full);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or SecurityException)
        {
            return null;
        }
    }

    private static bool IsUnderReferenceRoot(string path, IReadOnlyList<string> referenceRoots)
    {
        if (referenceRoots.Count == 0)
            return false;

        string fullPath;
        try
        {
            fullPath = System.IO.Path.GetFullPath(path);
        }
        catch
        {
            return false;
        }

        return referenceRoots.Any(root => fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase));
    }

    private static string EnsureTrailingSeparator(string path)
    {
        var separator = System.IO.Path.DirectorySeparatorChar;
        return path.EndsWith(separator) || path.EndsWith(System.IO.Path.AltDirectorySeparatorChar)
            ? path
            : path + separator;
    }

    private static string ResolveUniqueDestination(string directory, string fileName)
    {
        var safeName = string.IsNullOrWhiteSpace(fileName) ? "file" : fileName;
        var destination = System.IO.Path.Combine(directory, safeName);
        if (!File.Exists(destination))
            return destination;

        var stem = System.IO.Path.GetFileNameWithoutExtension(safeName);
        var extension = System.IO.Path.GetExtension(safeName);
        for (var i = 1; i < 10_000; i++)
        {
            destination = System.IO.Path.Combine(directory, $"{stem} ({i}){extension}");
            if (!File.Exists(destination))
                return destination;
        }

        return System.IO.Path.Combine(directory, $"{stem}-{Guid.NewGuid():N}{extension}");
    }

    internal static void WriteManifest(
        string batch,
        IReadOnlyList<DuplicateCleanupMoveResult> moved,
        IReadOnlyList<DuplicateCleanupFailure> failed)
    {
        try
        {
            var manifest = new StringBuilder();
            manifest.AppendLine("Images quarantine");
            manifest.AppendLine("Created: " + DateTimeOffset.Now.ToString("O"));
            manifest.AppendLine();

            foreach (var item in moved)
                manifest.AppendLine($"MOVED\t{item.SourcePath}\t{item.DestinationPath}");

            foreach (var item in failed)
                manifest.AppendLine($"FAILED\t{item.Path}\t{item.Error}");

            File.WriteAllText(System.IO.Path.Combine(batch, "manifest.tsv"), manifest.ToString(), Encoding.UTF8);
        }
        catch
        {
            // Quarantine must not fail because the recovery manifest could not be written.
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)Math.Max(0, bytes);
        var index = 0;
        while (value >= 1024 && index < units.Length - 1)
        {
            value /= 1024;
            index++;
        }

        return index == 0
            ? $"{bytes} {units[index]}"
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{value:0.##} {units[index]}");
    }

    private sealed class PerceptualHashTree
    {
        private Node? _root;

        public void Add(DuplicateCleanupCandidate candidate, ulong hash)
        {
            if (_root is null)
            {
                _root = new Node(candidate, hash);
                return;
            }

            var current = _root;
            while (true)
            {
                var distance = HammingDistance(hash, current.Hash);
                if (!current.Children.TryGetValue(distance, out var child))
                {
                    current.Children[distance] = new Node(candidate, hash);
                    return;
                }

                current = child;
            }
        }

        public IEnumerable<(DuplicateCleanupCandidate Candidate, int Distance)> FindWithin(ulong hash, int threshold)
        {
            if (_root is null)
                yield break;

            foreach (var match in FindWithin(_root, hash, threshold))
                yield return match;
        }

        private static IEnumerable<(DuplicateCleanupCandidate Candidate, int Distance)> FindWithin(
            Node node,
            ulong hash,
            int threshold)
        {
            var distance = HammingDistance(hash, node.Hash);
            if (distance <= threshold)
                yield return (node.Candidate, distance);

            var min = Math.Max(0, distance - threshold);
            var max = distance + threshold;
            foreach (var child in node.Children.Where(pair => pair.Key >= min && pair.Key <= max))
            {
                foreach (var match in FindWithin(child.Value, hash, threshold))
                    yield return match;
            }
        }

        private sealed class Node(DuplicateCleanupCandidate candidate, ulong hash)
        {
            public DuplicateCleanupCandidate Candidate { get; } = candidate;
            public ulong Hash { get; } = hash;
            public Dictionary<int, Node> Children { get; } = [];
        }
    }
}
