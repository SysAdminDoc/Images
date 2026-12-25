using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class BatchLaunchTests
{
    [Fact]
    public void Files_TakesTheExistingFilesAfterTheFlag_EachOnce()
    {
        using var temp = TestDirectory.Create();
        var first = Path.Combine(temp.Path, "a.jpg");
        var second = Path.Combine(temp.Path, "b.png");
        File.WriteAllText(first, "x");
        File.WriteAllText(second, "x");
        string[] args = ["--BATCH", first, Path.Combine(temp.Path, "missing.jpg"), first.ToUpperInvariant(), second];

        Assert.True(BatchLaunch.IsBatchCommand(args));
        Assert.False(BatchLaunch.IsBatchCommand([first]));
        Assert.Equal([first, second], BatchLaunch.Files(args, raw => App.TryResolveArgPath(raw, out var path) ? path : null));
    }

    [Fact]
    public async Task TwentyLaunchesStartedTogether_AllLandInTheOneBatchWindow()
    {
        var pipe = $"Images.Tests.Batch.{Guid.NewGuid():N}";
        var inbox = new BatchLaunch.Inbox();
        using var host = SingleInstanceService.Listen(path => Task.FromResult(inbox.Accept(path)), pipe);
        Assert.NotNull(host);

        var files = Enumerable.Range(0, 20).Select(i => $@"C:\Photos\IMG_{i:0000}.jpg").ToList();
        // Each launch is its own process, so each gets its own thread here, never a pool thread the
        // pipe server's replies need.
        var joined = await Task.WhenAll(files.Select(file => Task.Factory.StartNew(
            () => BatchLaunch.TryJoin([file], pipe), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));

        Assert.All(joined, Assert.True);
        var window = new List<string>();
        inbox.Attach(window.Add);
        Assert.Equal(files.Order(), window.Order());

        Assert.True(BatchLaunch.TryJoin([@"C:\Photos\late.jpg"], pipe));
        Assert.Equal(@"C:\Photos\late.jpg", window[^1]);
        Assert.False(BatchLaunch.TryJoin([@"C:\Photos\nobody.jpg"], $"Images.Tests.Batch.{Guid.NewGuid():N}", TimeSpan.FromMilliseconds(300)));
    }
}
