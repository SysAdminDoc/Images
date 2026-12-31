using Images.Services;

namespace Images.ViewModels;

/// <summary>
/// The gallery's near-duplicate stacks (V140-269): which photos belong together, which stacks are
/// open, and which photo stands for each one. Stacks are known by id, so an open stack survives the
/// stacks being worked out again for the same photos. A chosen cover is kept in settings by photo
/// (V140-314), so it outlasts a folder change, a restart and the stack's id changing.
/// </summary>
internal sealed class GalleryStackState
{
    private readonly SettingsService? _settings;
    private Dictionary<string, Stack> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<Stack> _stacks = [];
    private readonly HashSet<string> _expanded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _covers = new(StringComparer.Ordinal);
    private bool _itemsMarked;

    /// <param name="settings">Keeps chosen covers between folders and sessions; without it they last only in memory.</param>
    public GalleryStackState(SettingsService? settings = null)
    {
        _settings = settings;
    }

    public bool IsEmpty => _byPath.Count == 0;

    public void Use(IReadOnlyList<NearDuplicateStack> stacks)
    {
        var byPath = new Dictionary<string, Stack>(StringComparer.OrdinalIgnoreCase);
        var all = new List<Stack>(stacks.Count);
        foreach (var found in stacks)
        {
            var stack = new Stack(
                found.StackId,
                found.Assets.Select(asset => asset.SourcePath).ToHashSet(StringComparer.OrdinalIgnoreCase),
                found.Cover.SourcePath);
            all.Add(stack);
            foreach (var path in stack.Members)
                byPath.TryAdd(path, stack);
        }

        _byPath = byPath;
        _stacks = all;
        if (_settings is not null)
            UseChosenCovers(all, GalleryStackCovers.Read(_settings));
    }

    /// <summary>
    /// Reads the chosen covers from settings again, as after the privacy reset wiped them or its
    /// Undo put them back (V140-317). True when any stack now shows a different cover.
    /// </summary>
    public bool ReloadChosenCovers()
    {
        if (_settings is null)
            return false;

        var before = _stacks.Select(CoverOf).ToArray();
        UseChosenCovers(_stacks, GalleryStackCovers.Read(_settings));
        return !before.SequenceEqual(_stacks.Select(CoverOf), StringComparer.OrdinalIgnoreCase);
    }

    // Each stack takes the most recently chosen of its photos. A stack none of whose photos was
    // chosen, as when the chosen one left it, shows its default cover.
    private void UseChosenCovers(IReadOnlyList<Stack> stacks, IReadOnlyDictionary<string, int> chosen)
    {
        _covers.Clear();
        if (chosen.Count == 0)
            return;

        foreach (var stack in stacks)
        {
            string? cover = null;
            var newest = int.MaxValue;
            foreach (var path in stack.Members)
            {
                if (chosen.TryGetValue(path, out var rank) && rank < newest)
                    (cover, newest) = (path, rank);
            }

            if (cover is not null)
                _covers[stack.Id] = cover;
        }
    }

    public void Clear()
    {
        _byPath = new Dictionary<string, Stack>(StringComparer.OrdinalIgnoreCase);
        _stacks = [];
        _expanded.Clear();
        _covers.Clear();
    }

    /// <summary>
    /// Takes out photos that left the folder while its stacks are worked out again (V140-343). A
    /// stack left with one photo goes, and one that lost its default cover shows its first photo left.
    /// </summary>
    public void KeepOnly(IReadOnlySet<string> present)
    {
        if (_byPath.Keys.All(present.Contains))
            return;

        var byPath = new Dictionary<string, Stack>(StringComparer.OrdinalIgnoreCase);
        var kept = new List<Stack>(_stacks.Count);
        foreach (var stack in _stacks)
        {
            var members = stack.Members.Where(present.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (members.Count < 2)
                continue;

            var keptStack = members.Count == stack.Members.Count
                ? stack
                : stack with { Members = members, DefaultCover = members.Contains(stack.DefaultCover) ? stack.DefaultCover : members.First() };
            kept.Add(keptStack);
            foreach (var path in keptStack.Members)
                byPath.TryAdd(path, keptStack);
        }

        _byPath = byPath;
        _stacks = kept;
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

    /// <summary>Picking the default cover again, as an Undo does, forgets the stack's choice.</summary>
    public void SetCover(Stack stack, string path)
    {
        var chosen = string.Equals(path, stack.DefaultCover, StringComparison.OrdinalIgnoreCase) ? null : path;
        if (chosen is null)
            _covers.Remove(stack.Id);
        else
            _covers[stack.Id] = chosen;

        if (_settings is not null)
            GalleryStackCovers.Choose(_settings, stack.Members, chosen);
    }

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
