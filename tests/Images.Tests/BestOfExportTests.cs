using System.Collections.Concurrent;
using Images.Services;

namespace Images.Tests;

public sealed class BestOfExportTests
{
    // A stand-in score per format so the search path is known: at a target of 80, JPEG passes
    // from 80 up, WebP from 75, AVIF from 65 and JPEG XL from 70.
    private static readonly Dictionary<string, double> Offsets = new()
    {
        [".jpg"] = 0,
        [".webp"] = 5,
        [".avif"] = 15,
        [".jxl"] = 10
    };

    [Fact]
    public void Run_HalvesEachFormatsQualities_AndKeepsTheSmallestFileThatMeetsTheTarget()
    {
        using var prepared = ImageExportService.PrepareBase(ExportEncoderIntegrationTests.Bitmap(96, 64), null, 0, 0, out var regions);
        var decoded = new ConcurrentBag<(uint Width, uint Height)>();
        var reported = new ConcurrentBag<BestOfCandidate>();

        var result = BestOfExport.Run(
            prepared,
            regions,
            keepMetadata: false,
            target: 80,
            ExportEncoderSettings.Default,
            TestContext.Current.CancellationToken,
            new SynchronousProgress(reported.Add),
            ExportEncoderServiceTests.MissingEncoder,
            encoderRunner: (_, _, _) => throw new InvalidOperationException("No outside encoder may run."),
            score: (_, encoded, extension, quality, _) =>
            {
                // The bytes must be a real file in that format.
                using var image = MagickSafeReader.Read(encoded, extension);
                decoded.Add((image.Width, image.Height));
                return quality + Offsets[extension];
            });

        // Seven JPEG qualities take three halvings (80 passes, 70 and 75 fall short); the five
        // of each other format take three too.
        Assert.Equal(
            new Dictionary<string, uint[]>
            {
                ["JPEG"] = [70, 75, 80],
                ["WebP"] = [60, 70, 80],
                ["AVIF"] = [50, 60, 70],
                ["JPEG XL"] = [60, 70, 80]
            },
            result.Tried.GroupBy(candidate => candidate.Format).ToDictionary(group => group.Key, group => group.Select(candidate => candidate.Quality).ToArray()));
        Assert.Equal(12, decoded.Count);
        Assert.All(decoded, size => Assert.Equal((96u, 64u), size));
        Assert.Equal(12, reported.Count);
        Assert.All(result.Tried, candidate => Assert.True(candidate.Bytes > 0));
        Assert.Equal(
            ["JPEG80", "WebP80", "AVIF70", "JPEG XL70", "JPEG XL80"],
            result.Tried.Where(candidate => candidate.MeetsTarget).Select(candidate => candidate.Format + candidate.Quality));

        var smallest = result.Tried.Where(candidate => candidate.MeetsTarget).MinBy(candidate => candidate.Bytes);
        Assert.Equal(smallest, result.Winner);
    }

    [Fact]
    public void Run_StopsBeforeTheFirstTry_WhenCanceled()
    {
        using var prepared = ImageExportService.PrepareBase(ExportEncoderIntegrationTests.Bitmap(8, 6), null, 0, 0, out var regions);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => BestOfExport.Run(
            prepared,
            regions,
            false,
            80,
            null,
            cts.Token,
            inspectEncoder: ExportEncoderServiceTests.MissingEncoder,
            score: (_, _, _, _, _) => throw new InvalidOperationException("Nothing may be scored.")));
    }

    private sealed class SynchronousProgress(Action<BestOfCandidate> report) : IProgress<BestOfCandidate>
    {
        public void Report(BestOfCandidate value) => report(value);
    }
}
