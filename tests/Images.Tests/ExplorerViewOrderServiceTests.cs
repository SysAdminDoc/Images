using Images.Services;

namespace Images.Tests;

// V140-27: next and previous follow the Explorer window a file was opened from.
public sealed class ExplorerViewOrderServiceTests
{
    public static TheoryData<string, bool, string?, DirectorySortMode?> Sorts => new()
    {
        { "modified", false, null, DirectorySortMode.ModifiedNewest },
        { "modified", true, null, DirectorySortMode.ModifiedOldest },
        { "size", false, null, DirectorySortMode.SizeLargest },
        { "size", true, null, DirectorySortMode.SizeSmallest },
        { "name", true, null, DirectorySortMode.ExplorerLike },
        { "name", false, null, DirectorySortMode.NameDescending },
        { "name", true, "type", DirectorySortMode.ExtensionThenName },
        // V140-265: Explorer's default "Date" column. V140-304: "Date taken" orders files without
        // a capture date differently, so it has its own sort.
        { "date", true, null, DirectorySortMode.DateOldest },
        { "date", false, null, DirectorySortMode.DateNewest },
        { "date taken", true, null, DirectorySortMode.TakenOldest },
        { "date taken", false, null, DirectorySortMode.TakenNewest },
        { "name", true, "date", DirectorySortMode.DateOldest },
    };

    [Theory]
    [MemberData(nameof(Sorts))]
    public void Map_GivesTheViewerSortForExplorersSortAndGrouping(string sort, bool ascending, string? group, DirectorySortMode? expected)
    {
        Assert.Equal(expected, ExplorerViewOrderService.Map(Key(sort), ascending, group is null ? default : Key(group), true));
    }

    [Fact]
    public void TryGet_WithNoAnswerInTime_LeavesTheSavedSort()
    {
        // ImageGlass 10.1 had to fix navigation that broke when Explorer's order couldn't be read.
        var silent = new TaskCompletionSource<DirectorySortMode?>().Task;
        Assert.Null(ExplorerViewOrderService.TryGet(silent, TimeSpan.FromMilliseconds(30)));

        using var temp = TestDirectory.Create();
        Assert.Null(ExplorerViewOrderService.TryGet(ExplorerViewOrderService.ReadAsync(temp.Path), TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void ExplorerLikeName_FollowsTheNumericOrderPolicy()
    {
        Assert.True(DirectoryNavigator.CompareExplorerLikeName(@"C:\p\img2.jpg", @"C:\p\img10.jpg", numbersAsText: false) < 0);
        Assert.True(DirectoryNavigator.CompareExplorerLikeName(@"C:\p\img2.jpg", @"C:\p\img10.jpg", numbersAsText: true) > 0);
    }

    private static ShellPropertyKey Key(string name) => name switch
    {
        "modified" => ExplorerViewOrderService.DateModified,
        "size" => ExplorerViewOrderService.Size,
        "name" => ExplorerViewOrderService.ItemNameDisplay,
        "type" => ExplorerViewOrderService.ItemTypeText,
        // The PROPERTYKEYs Explorer hands back: System.ItemDate and System.Photo.DateTaken.
        "date" => new ShellPropertyKey(new Guid("F7DB74B4-4287-4103-AFBA-F1B13DCD75CF"), 100),
        "date taken" => new ShellPropertyKey(new Guid("14B81DA1-0135-4D31-96D9-6CBFC9671A99"), 36867),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };
}
