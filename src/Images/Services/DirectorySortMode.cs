using Images.Localization;

namespace Images.Services;

public enum DirectorySortMode
{
    NaturalName,
    ExplorerLike,
    NameDescending,
    ModifiedNewest,
    ModifiedOldest,
    CreatedNewest,
    CreatedOldest,
    SizeLargest,
    SizeSmallest,
    ExtensionThenName,
    TakenNewest,
    TakenOldest,
    WidthLargest,
    HeightLargest,
    MegapixelsLargest,
    Random,
    DateNewest,
    DateOldest
}

public static class DirectorySortModeInfo
{
    public static IReadOnlyList<DirectorySortMode> All { get; } =
    [
        DirectorySortMode.NaturalName,
        DirectorySortMode.ExplorerLike,
        DirectorySortMode.NameDescending,
        DirectorySortMode.TakenNewest,
        DirectorySortMode.TakenOldest,
        DirectorySortMode.DateNewest,
        DirectorySortMode.DateOldest,
        DirectorySortMode.ModifiedNewest,
        DirectorySortMode.ModifiedOldest,
        DirectorySortMode.CreatedNewest,
        DirectorySortMode.CreatedOldest,
        DirectorySortMode.SizeLargest,
        DirectorySortMode.SizeSmallest,
        DirectorySortMode.WidthLargest,
        DirectorySortMode.HeightLargest,
        DirectorySortMode.MegapixelsLargest,
        DirectorySortMode.ExtensionThenName,
        DirectorySortMode.Random
    ];

    public static string DisplayName(DirectorySortMode mode) => mode switch
    {
        DirectorySortMode.ExplorerLike => Strings.Get("MainUiExplorerLikeNameOrder"),
        DirectorySortMode.NameDescending => Strings.Get("MainUiNameZToA"),
        DirectorySortMode.ModifiedNewest => Strings.Get("MainUiModifiedNewestFirst"),
        DirectorySortMode.ModifiedOldest => Strings.Get("MainUiModifiedOldestFirst"),
        DirectorySortMode.CreatedNewest => Strings.Get("MainUiCreatedNewestFirst"),
        DirectorySortMode.CreatedOldest => Strings.Get("MainUiCreatedOldestFirst"),
        DirectorySortMode.SizeLargest => Strings.Get("MainUiSizeLargestFirst"),
        DirectorySortMode.SizeSmallest => Strings.Get("MainUiSizeSmallestFirst"),
        DirectorySortMode.ExtensionThenName => Strings.Get("MainUiTypeThenName"),
        DirectorySortMode.TakenNewest => Strings.SortTakenNewest,
        DirectorySortMode.TakenOldest => Strings.SortTakenOldest,
        DirectorySortMode.DateNewest => Strings.SortDateNewest,
        DirectorySortMode.DateOldest => Strings.SortDateOldest,
        DirectorySortMode.WidthLargest => Strings.SortWidthLargest,
        DirectorySortMode.HeightLargest => Strings.SortHeightLargest,
        DirectorySortMode.MegapixelsLargest => Strings.SortMegapixelsLargest,
        DirectorySortMode.Random => Strings.SortRandom,
        _ => Strings.Get("MainUiNameNatural")
    };

    public static string ShortLabel(DirectorySortMode mode) => mode switch
    {
        DirectorySortMode.ExplorerLike => Strings.SortShortExplorer,
        DirectorySortMode.NameDescending => Strings.SortShortNameDescending,
        DirectorySortMode.ModifiedNewest => Strings.SortShortNewest,
        DirectorySortMode.ModifiedOldest => Strings.SortShortOldest,
        DirectorySortMode.CreatedNewest => Strings.SortShortCreated,
        DirectorySortMode.CreatedOldest => Strings.SortShortCreatedOld,
        DirectorySortMode.SizeLargest => Strings.SortShortLargest,
        DirectorySortMode.SizeSmallest => Strings.SortShortSmallest,
        DirectorySortMode.ExtensionThenName => Strings.SortShortType,
        DirectorySortMode.TakenNewest => Strings.SortShortTaken,
        DirectorySortMode.TakenOldest => Strings.SortShortTakenOld,
        DirectorySortMode.DateNewest => Strings.SortShortDate,
        DirectorySortMode.DateOldest => Strings.SortShortDateOld,
        DirectorySortMode.WidthLargest => Strings.SortShortWidth,
        DirectorySortMode.HeightLargest => Strings.SortShortHeight,
        DirectorySortMode.MegapixelsLargest => Strings.SortShortMegapixels,
        DirectorySortMode.Random => Strings.SortShortRandom,
        _ => Strings.SortShortName
    };

    /// <summary>The sorts that need each file's capture date or pixel size, read off the window's thread.</summary>
    public static bool ReadsPhotoFacts(DirectorySortMode mode) => mode
        is DirectorySortMode.TakenNewest or DirectorySortMode.TakenOldest
        or DirectorySortMode.DateNewest or DirectorySortMode.DateOldest
        or DirectorySortMode.WidthLargest or DirectorySortMode.HeightLargest or DirectorySortMode.MegapixelsLargest;

    public static bool TryParseCommandParameter(object? value, out DirectorySortMode mode)
    {
        if (value is DirectorySortMode typed)
        {
            mode = typed;
            return true;
        }

        if (value is string text && Enum.TryParse(text, ignoreCase: true, out DirectorySortMode parsed))
        {
            mode = parsed;
            return true;
        }

        mode = DirectorySortMode.NaturalName;
        return false;
    }
}
