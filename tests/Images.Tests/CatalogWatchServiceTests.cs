using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class CatalogWatchServiceTests
{
    [Fact]
    public async Task StartAsync_ScansRegisteredRootsAndWatcherAppliesFileDelta()
    {
        using var temp = TestDirectory.Create();
        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        Assert.True(catalog.RegisterRoot(temp.Path));
        using var watcher = new CatalogWatchService(catalog, TimeSpan.FromMilliseconds(40), TimeSpan.FromHours(1));

        await watcher.StartAsync();
        var path = Path.Combine(temp.Path, "arrived.png");
        using (var image = new MagickImage(MagickColors.Blue, 4, 4) { Format = MagickFormat.Png })
            image.Write(path);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
        while (catalog.GetByPath(path) is null && DateTime.UtcNow < deadline)
            await Task.Delay(50);

        Assert.NotNull(catalog.GetByPath(path));
    }

    [Fact]
    public async Task AFileArrivingDuringAScan_WaitsForIt_AndThenOneMoreRuns()
    {
        using var temp = TestDirectory.Create();
        var library = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;
        using (var image = new MagickImage(MagickColors.Green, 4, 4) { Format = MagickFormat.Png })
            image.Write(Path.Combine(library, "first.png"));
        using var hashing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim(true);
        string Hash(string path, CancellationToken token)
        {
            hashing.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return Path.GetFileName(path);
        }

        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"), CatalogService.ReadSidecarFileSummary, Hash);
        Assert.True(catalog.RegisterRoot(library));
        using var watcher = new CatalogWatchService(catalog, TimeSpan.FromMilliseconds(40), TimeSpan.FromHours(1));
        await watcher.StartAsync();
        Assert.Equal(1, watcher.RefreshCount);

        // A slow file holds the next scan, and three more arrive while it runs.
        release.Reset();
        hashing.Reset();
        var slow = Path.Combine(library, "slow.png");
        using (var image = new MagickImage(MagickColors.Red, 5, 4) { Format = MagickFormat.Png })
            image.Write(slow);
        Assert.True(hashing.Wait(TimeSpan.FromSeconds(15)));
        var late = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var path = Path.Combine(library, $"late{i}.png");
            using (var image = new MagickImage(MagickColors.Blue, 6 + (uint)i, 4) { Format = MagickFormat.Png })
                image.Write(path);
            late.Add(path);
            await Task.Delay(100);
        }

        release.Set();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (late.Any(path => catalog.GetByPath(path) is null) && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        await Task.Delay(500);

        Assert.NotNull(catalog.GetByPath(slow));
        Assert.All(late, path => Assert.NotNull(catalog.GetByPath(path)));
        // The first scan, the slow one that wasn't canceled, and one more for the late files.
        Assert.Equal(3, watcher.RefreshCount);
    }

    // V140-209: the watchers report changes, so a tick with nothing to notice must not scan. A
    // folder that goes away and comes back is scanned once for each change.
    [Fact]
    public async Task AnIdleTickScansNothing_AndAFolderThatComesBackIsScannedOnce()
    {
        using var temp = TestDirectory.Create();
        var library = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;
        var photo = Path.Combine(library, "kept.png");
        using (var image = new MagickImage(MagickColors.Green, 4, 4) { Format = MagickFormat.Png })
            image.Write(photo);
        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        Assert.True(catalog.RegisterRoot(library));
        using var watcher = new CatalogWatchService(catalog, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(25));

        await watcher.StartAsync(TestContext.Current.CancellationToken);
        var afterStart = watcher.RefreshCount;
        await Task.Delay(600, TestContext.Current.CancellationToken);
        Assert.Equal(afterStart, watcher.RefreshCount);

        var away = library + "-away";
        Directory.Move(library, away);
        await WaitUntil(() => watcher.RefreshCount > afterStart);
        await Task.Delay(400, TestContext.Current.CancellationToken);
        var whileOffline = watcher.RefreshCount;
        Assert.NotNull(catalog.GetByPath(photo));

        Directory.Move(away, library);
        await WaitUntil(() => watcher.RefreshCount > whileOffline);
        await Task.Delay(600, TestContext.Current.CancellationToken);

        Assert.Equal(whileOffline + 1, watcher.RefreshCount);
        Assert.NotNull(catalog.GetByPath(photo));
    }

    // V140-381: a rating another program writes into a sidecar while Images runs reaches the
    // catalog without a restart, and Images' own sidecar write doesn't start a scan.
    [Fact]
    public async Task ASidecarAnotherProgramChanges_ReachesTheCatalog_AndImagesOwnWriteStartsNoScan()
    {
        using var temp = TestDirectory.Create();
        var library = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;
        var photo = Path.Combine(library, "photo.png");
        using (var image = new MagickImage(MagickColors.Green, 4, 4) { Format = MagickFormat.Png })
            image.Write(photo);
        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        Assert.True(catalog.RegisterRoot(library));
        using var watcher = new CatalogWatchService(catalog, TimeSpan.FromMilliseconds(40), TimeSpan.FromHours(1));
        await watcher.StartAsync(TestContext.Current.CancellationToken);

        File.WriteAllText(photo + ".xmp", RatedSidecar(3));
        await WaitUntil(() => catalog.GetByPath(photo)?.Rating == 3);
        int settled;
        do
        {
            settled = watcher.RefreshCount;
            await Task.Delay(300, TestContext.Current.CancellationToken);
        }
        while (watcher.RefreshCount != settled);

        SidecarWriter.SaveAtomically(System.Xml.Linq.XDocument.Parse(RatedSidecar(5)), photo + ".xmp");
        Assert.True(catalog.RefreshSidecar(photo));
        await Task.Delay(600, TestContext.Current.CancellationToken);

        Assert.Equal(settled, watcher.RefreshCount);
        Assert.Equal(5, catalog.GetByPath(photo)!.Rating);

        static string RatedSidecar(int rating) => $"""
            <x:xmpmeta xmlns:x="adobe:ns:meta/" xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:xmp="http://ns.adobe.com/xap/1.0/">
              <rdf:RDF><rdf:Description xmp:Rating="{rating}"/></rdf:RDF>
            </x:xmpmeta>
            """;
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(25);
        Assert.True(condition(), "The watch service never noticed the change.");
    }

    [Fact]
    public async Task StartAsync_WithASidecarOverTheSizeLimit_CatalogsThePhotoAndKeepsWatching()
    {
        using var temp = TestDirectory.Create();
        var heavy = Path.Combine(temp.Path, "heavy.png");
        using (var image = new MagickImage(MagickColors.Red, 4, 4) { Format = MagickFormat.Png })
            image.Write(heavy);
        using (var sidecar = File.Create(heavy + ".xmp"))
            sidecar.SetLength(17L * 1024 * 1024);
        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        Assert.True(catalog.RegisterRoot(temp.Path));
        using var watcher = new CatalogWatchService(catalog, TimeSpan.FromMilliseconds(40), TimeSpan.FromHours(1));

        await watcher.StartAsync();
        Assert.NotNull(catalog.GetByPath(heavy));

        var path = Path.Combine(temp.Path, "arrived.png");
        using (var image = new MagickImage(MagickColors.Blue, 4, 4) { Format = MagickFormat.Png })
            image.Write(path);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
        while (catalog.GetByPath(path) is null && DateTime.UtcNow < deadline)
            await Task.Delay(50);

        Assert.NotNull(catalog.GetByPath(path));
    }
}
