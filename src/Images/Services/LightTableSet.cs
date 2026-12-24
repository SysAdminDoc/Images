namespace Images.Services;

/// <summary>
/// The photos on the Light Table: the open photo and the ones after it in folder order, where
/// burst shots and near-duplicates sit next to each other. Holds 2 to 8; starts with up to 4.
/// </summary>
public sealed class LightTableSet
{
    public const int MinimumTiles = 2;
    public const int MaximumTiles = 8;
    public const int StartingTiles = 4;

    private readonly IReadOnlyList<string> _folder;
    private readonly List<string> _paths = [];
    private int _nextIndex;

    public LightTableSet(IReadOnlyList<string> folderFiles, int currentIndex)
    {
        ArgumentNullException.ThrowIfNull(folderFiles);
        _folder = folderFiles;
        _nextIndex = Math.Clamp(currentIndex, 0, folderFiles.Count);
        while (_paths.Count < StartingTiles && TakeNext())
        {
        }
    }

    public IReadOnlyList<string> Paths => _paths;

    public bool CanAdd => _paths.Count < MaximumTiles && HasMoreFiles();

    public bool CanRemove => _paths.Count > MinimumTiles;

    public bool AddNext() => _paths.Count < MaximumTiles && TakeNext();

    public bool Remove(string path)
        => CanRemove && _paths.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)) > 0;

    /// <summary>Columns for a grid of <paramref name="count"/> tiles: 2 across, then 2x2, 3x2 and 4x2.</summary>
    public static int ColumnsFor(int count)
        => count <= 2 ? Math.Max(1, count) : count <= 4 ? 2 : count <= 6 ? 3 : 4;

    private bool HasMoreFiles()
    {
        for (var i = _nextIndex; i < _folder.Count; i++)
        {
            if (IsCandidate(_folder[i]))
                return true;
        }

        return false;
    }

    private bool TakeNext()
    {
        while (_nextIndex < _folder.Count)
        {
            var path = _folder[_nextIndex++];
            if (IsCandidate(path))
            {
                _paths.Add(path);
                return true;
            }
        }

        return false;
    }

    // Archive books open as a reader, not as one picture, so they stay off the table.
    private bool IsCandidate(string path)
        => !string.IsNullOrWhiteSpace(path) &&
           !SupportedImageFormats.IsArchive(path) &&
           !_paths.Contains(path, StringComparer.OrdinalIgnoreCase);
}
