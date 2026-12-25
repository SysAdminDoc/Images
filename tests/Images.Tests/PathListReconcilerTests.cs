using System.Collections.Specialized;
using System.Diagnostics;
using Images.ViewModels;

namespace Images.Tests;

public sealed class PathListReconcilerTests
{
    private sealed record Tile(string Path);

    [Fact]
    public void ReversingTwentyThousandTiles_IsOneReset_AndHidingOneTileIsOneRemove()
    {
        var tiles = Enumerable.Range(0, 20_000).Select(i => new Tile($@"C:\photos\IMG_{i:00000}.jpg")).ToArray();
        var list = new BulkObservableCollection<Tile>();
        PathListReconciler.Apply(list, tiles, tile => tile.Path);
        var notices = new List<NotifyCollectionChangedAction>();
        list.CollectionChanged += (_, e) => notices.Add(e.Action);

        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        var reversed = tiles.Reverse().ToArray();
        PathListReconciler.Apply(list, reversed, tile => tile.Path);
        var spent = Process.GetCurrentProcess().TotalProcessorTime - cpu;

        Assert.Equal([NotifyCollectionChangedAction.Reset], notices);
        Assert.Equal(reversed, list);
        // Process time, which counts other tests' threads too, so this only catches the old
        // quadratic walk (minutes), not a few milliseconds of noise.
        Assert.True(spent < TimeSpan.FromSeconds(5), $"Took {spent.TotalMilliseconds:0} ms of CPU.");

        notices.Clear();
        var oneHidden = reversed.Where((_, index) => index != 7).ToArray();
        PathListReconciler.Apply(list, oneHidden, tile => tile.Path);
        Assert.Equal([NotifyCollectionChangedAction.Remove], notices);
        Assert.Equal(oneHidden, list);

        notices.Clear();
        PathListReconciler.Apply(list, reversed, tile => tile.Path);
        Assert.Equal([NotifyCollectionChangedAction.Add], notices);
        Assert.Equal(reversed, list);

        // A refreshed tile for the same path (another casing too) replaces in place.
        notices.Clear();
        var refreshed = reversed.ToArray();
        refreshed[3] = new Tile(refreshed[3].Path.ToUpperInvariant());
        PathListReconciler.Apply(list, refreshed, tile => tile.Path);
        Assert.Equal([NotifyCollectionChangedAction.Replace], notices);
        Assert.Same(refreshed[3], list[3]);
    }
}
