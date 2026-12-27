using Images.Services;

namespace Images.ViewModels;

/// <summary>
/// The gallery's near-duplicate stacks (V140-269): which photos belong together, which stacks are
/// open, and which photo stands for each one. Stacks are known by id, so an open stack or a chosen
/// cover survives the stacks being worked out again for the same photos.
/// </summary>
internal sealed class GalleryStackState
{
    private Dictionary<string, Stack> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expanded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _covers = new(StringComparer.Ordinal);
    private bool _itemsMarked;

    public bool IsEmpty => _byPath.Count == 0;

    public void Use(IReadOnlyList<NearDuplicateStack> stacks)
    {
        var byPath = new Dictionary<string, Stack>(StringComparer.OrdinalIgnoreCase);
        foreach (var found in stacks)
        {
            var stack = new Stack(
                found.StackId,
                found.Assets.Select(asset => asset.SourcePath).ToHashSet(StringComparer.OrdinalIgnoreCase),
                found.Cover.SourcePath);
            foreach (var path in stack.Members)
                byPath.TryAdd(path, stack);
        }

        _byPath = byPath;
    }

    public void Clear()
    {
        _byPath = new Dictionary<string, Stack>(StringComparer.OrdinalIgnoreCase);
        _expanded.Clear();
        _covers.Clear();
    }

    public bool TryGet(string path, out Stack stack) => _byPath.TryGetValue(path, out stack!);

    public string CoverOf(Stack stack)
        => _covers.TryGetValue(stack.Id, out var chosen) && stack.Members.Contains(chosen) ? chosen : stack.DefaultCover;

    public bool IsExpanded(Stack stack) => _expanded.Contains(stack.Id);

    public void Toggle(Stack stack)
    {
        if (!_expanded.Remove(stack.Id))
            _expanded.Add(stack.Id);
    }

    public void SetCover(Stack stack, string path) => _covers[stack.Id] = path;

    /// <summary>
    /// Folds each closed stack into one tile: its cover, or the first of its photos the filter
    /// lets through when the cover isn't. Every folder tile is told its stack, so a photo shows the
    /// right badge once its stack opens.
    /// </summary>
    public IReadOnlyList<FolderPreviewItem> Apply(IReadOnlyList<FolderPreviewItem> all, IReadOnlyList<FolderPreviewItem> visible)
    {
        if (IsEmpty)
        {
            Reset(all);
            return visible;
        }

        HashSet<string>? visiblePaths = null;
        if (visible.Count != all.Count)
            visiblePaths = visible.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var representatives = new Dictionary<string, FolderPreviewItem>(StringComparer.Ordinal);
        var shown = new List<FolderPreviewItem>(visible.Count);
        foreach (var item in visible)
        {
            if (!_byPath.TryGetValue(item.Path, out var stack) || IsExpanded(stack))
            {
                shown.Add(item);
                continue;
            }

            var cover = CoverOf(stack);
            var coverVisible = visiblePaths is null || visiblePaths.Contains(cover);
            if ((string.Equals(item.Path, cover, StringComparison.OrdinalIgnoreCase) || !coverVisible) &&
                representatives.TryAdd(stack.Id, item))
                shown.Add(item);
        }

        foreach (var item in all)
        {
            if (_byPath.TryGetValue(item.Path, out var stack))
            {
                var expanded = IsExpanded(stack);
                item.SetStack(
                    stack.Members.Count,
                    string.Equals(item.Path, CoverOf(stack), StringComparison.OrdinalIgnoreCase),
                    expanded,
                    showBadge: expanded || (representatives.TryGetValue(stack.Id, out var representative) && ReferenceEquals(representative, item)));
            }
            else
            {
                item.SetStack(0, false, false, false);
            }
        }

        _itemsMarked = true;
        return shown;
    }

    /// <summary>Takes the stack badges off every tile.</summary>
    public void Reset(IReadOnlyList<FolderPreviewItem> all)
    {
        if (!_itemsMarked)
            return;

        foreach (var item in all)
            item.SetStack(0, false, false, false);
        _itemsMarked = false;
    }

    internal sealed record Stack(string Id, HashSet<string> Members, string DefaultCover);
}
