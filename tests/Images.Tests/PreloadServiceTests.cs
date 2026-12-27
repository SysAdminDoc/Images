using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class PreloadServiceTests
{
    [Fact]
    public async Task Enqueue_QueuesCandidateProbeOffCallerThread()
    {
        using var probeEntered = new ManualResetEventSlim();
        using var releaseProbe = new ManualResetEventSlim();
        var callerThreadId = Environment.CurrentManagedThreadId;
        var probeThreadId = callerThreadId;
        var service = new PreloadService(_ =>
        {
            probeThreadId = Environment.CurrentManagedThreadId;
            probeEntered.Set();
            releaseProbe.Wait(TimeSpan.FromSeconds(5));
            return PreloadProbeResult.Skip("test probe");
        });

        try
        {
            var started = DateTime.UtcNow;
            service.Enqueue("blocked-probe.jpg");
            var elapsed = DateTime.UtcNow - started;

            Assert.True(elapsed < TimeSpan.FromSeconds(1), $"Enqueue blocked for {elapsed}.");
            Assert.True(probeEntered.Wait(TimeSpan.FromSeconds(5)), "The background probe did not start.");
            Assert.NotEqual(callerThreadId, probeThreadId);

            releaseProbe.Set();
            var preload = service.TryGetInFlight("blocked-probe.jpg");
            Assert.NotNull(preload);
            Assert.Null(await preload.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            releaseProbe.Set();
            service.Dispose();
        }
    }

    [Fact]
    public async Task Enqueue_DocumentNamedLikeAPhoto_IsNotDecoded()
    {
        using var temp = TestDirectory.Create();
        var document = temp.WriteFile("photo.jpg", "%PDF-1.4 ");
        var photo = temp.WriteFile("other.jpg", "any other content");
        var decoded = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var service = new PreloadService(probeCandidate: null, load: path =>
        {
            decoded.Enqueue(path);
            throw new NotSupportedException();
        });

        foreach (var path in new[] { document, photo })
        {
            service.Enqueue(path);
            var preload = service.TryGetInFlight(path);
            Assert.NotNull(preload);
            Assert.Null(await preload.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        }

        Assert.Equal([photo], decoded);
    }

    // V140-290: preload skipped Ghostscript files but not microscopy ones, so paging next to a CZI
    // started a Java conversion nobody had opened. Opening the file still converts it.
    [Fact]
    public void Enqueue_NeverStartsABioFormatsConversion_ButOpeningTheFileStillDoes()
    {
        using var temp = TestDirectory.Create();
        var czi = temp.WriteFile("cells.czi", "ZISRAWFILE not really");
        // Lists the microscopy extensions in folders, as the app does at start.
        BioFormatsBridge.Configure(null, null);
        var probes = 0;
        var loads = 0;
        using var service = new PreloadService(
            probeCandidate: _ =>
            {
                Interlocked.Increment(ref probes);
                return PreloadProbeResult.Allow((DateTime.UtcNow, 1));
            },
            load: path =>
            {
                Interlocked.Increment(ref loads);
                return ImageLoader.Load(path);
            });

        service.Enqueue(czi);

        Assert.Null(service.TryGetInFlight(czi));
        Assert.Equal(0, Volatile.Read(ref probes));
        Assert.Equal(0, Volatile.Read(ref loads));

        // Opening it goes to the conversion, which here says the tools aren't set.
        var error = Assert.Throws<InvalidOperationException>(() => ImageLoader.Load(czi));
        Assert.Contains("needs Bio-Formats tools", error.Message);
    }

    [Fact]
    public async Task Enqueue_WhenTheTypeCannotBeRead_DoesNotDecode()
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile("photo.jpg", "%PDF-1.4 ");
        var decoded = 0;
        using var service = new PreloadService(probeCandidate: null, load: _ =>
        {
            Interlocked.Increment(ref decoded);
            throw new NotSupportedException();
        });

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            service.Enqueue(path);
            var preload = service.TryGetInFlight(path);
            Assert.NotNull(preload);
            Assert.Null(await preload.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        }

        Assert.Equal(0, decoded);
    }

    [Fact]
    public void CreateAndDispose_DoesNotThrow()
    {
        var ex = Record.Exception(() =>
        {
            using var service = new PreloadService();
        });

        Assert.Null(ex);
    }

    [Fact]
    public void TryGet_OnEmptyCache_ReturnsNull()
    {
        using var service = new PreloadService();

        var result = service.TryGet("nonexistent.jpg");

        Assert.Null(result);
    }

    [Fact]
    public void Reset_OnEmptyCache_DoesNotThrow()
    {
        using var service = new PreloadService();

        var ex = Record.Exception(() => service.Reset());

        Assert.Null(ex);
    }

    [Fact]
    public void TryGet_AfterDispose_ReturnsNull()
    {
        var service = new PreloadService();
        service.Dispose();

        var result = service.TryGet("test.jpg");

        Assert.Null(result);
    }
}
