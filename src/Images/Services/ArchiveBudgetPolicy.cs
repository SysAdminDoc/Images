using System.Text;

namespace Images.Services;

public enum ArchiveBudgetKind
{
    EntryCount,
    EntryNameBytes,
    AggregatePageBytes,
    CompressionRatio,
}

public sealed class ArchiveBudgetExceededException : InvalidOperationException
{
    public ArchiveBudgetExceededException(ArchiveBudgetKind budget, string message)
        : base(message)
    {
        Budget = budget;
    }

    public ArchiveBudgetKind Budget { get; }
}

/// <summary>
/// Stateful limits for archive metadata enumeration. The messages intentionally omit entry and
/// archive names so hostile metadata cannot be reflected into UI or diagnostics.
/// </summary>
public sealed class ArchiveBudgetPolicy
{
    public const int MaxEntryCount = 10_000;
    public const long MaxEntryNameBytes = 4L * 1024 * 1024;
    public const long MaxAggregatePageBytes = 4L * 1024 * 1024 * 1024;
    public const long MaxCompressionRatio = 1_000;

    private int _entryCount;
    private long _entryNameBytes;
    private long _aggregatePageBytes;

    internal void AccountEntry(string entryName)
    {
        _entryCount++;
        if (_entryCount > MaxEntryCount)
        {
            throw new ArchiveBudgetExceededException(
                ArchiveBudgetKind.EntryCount,
                "Archive entry count exceeds the 10,000-entry safety budget.");
        }

        _entryNameBytes += Encoding.UTF8.GetByteCount(entryName);
        if (_entryNameBytes > MaxEntryNameBytes)
        {
            throw new ArchiveBudgetExceededException(
                ArchiveBudgetKind.EntryNameBytes,
                "Archive entry-name metadata exceeds the 4 MiB safety budget.");
        }
    }

    internal void AccountPage(long declaredSize, long compressedSize)
    {
        AddDeclaredBytes(declaredSize);

        // Some archive formats do not expose a compressed size. Enforce the ratio whenever both
        // sides are known.
        CheckRatio(declaredSize, compressedSize);
    }

    /// <summary>
    /// One entry of a solid archive, picture or not. Reaching a page decompresses every entry
    /// ahead of it in the block, so all of them count against the size budget, and against the
    /// ratio as a share of the whole archive file, since solid formats report no packed size per
    /// entry.
    /// </summary>
    internal void AccountSolidEntry(long declaredSize, long archiveBytes)
    {
        if (declaredSize <= 0)
            return;

        AddDeclaredBytes(declaredSize);
        CheckRatio(_aggregatePageBytes, archiveBytes);
    }

    private void AddDeclaredBytes(long declaredSize)
    {
        if (declaredSize > MaxAggregatePageBytes - _aggregatePageBytes)
        {
            throw new ArchiveBudgetExceededException(
                ArchiveBudgetKind.AggregatePageBytes,
                "Archive image pages exceed the 4 GiB declared-size safety budget.");
        }

        _aggregatePageBytes += declaredSize;
    }

    // Without multiplying attacker-controlled values and risking overflow.
    private static void CheckRatio(long declaredSize, long compressedSize)
    {
        var wholeRatio = compressedSize > 0 ? declaredSize / compressedSize : 0;
        var ratioRemainder = compressedSize > 0 ? declaredSize % compressedSize : 0;
        if (declaredSize > 0 && compressedSize > 0 &&
            (wholeRatio > MaxCompressionRatio ||
             (wholeRatio == MaxCompressionRatio && ratioRemainder > 0)))
        {
            throw new ArchiveBudgetExceededException(
                ArchiveBudgetKind.CompressionRatio,
                "An archive image page exceeds the 1000:1 compression-ratio safety budget.");
        }
    }
}
