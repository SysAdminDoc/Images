using System.Collections.Concurrent;
using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

// V50-07: real folders, a real watcher and the real batch run, on short timings.
[Collection("TimingSensitive")]
public sealed class WatchFolderServiceTests
{
    private static readonly TimeSpan StableFor = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

    [Fact]
    public void AFileCopiedIn_IsProcessedOnceAfterItSettles_AndARestartDoesntRedoIt()
    {
        using var temp = TestDirectory.Create();
        var (rule, ledger) = Setup(temp.Path);
        var reports = new ConcurrentQueue<WatchFolderReport>();

        using (var watch = new WatchFolderService([rule], ledger, new BatchProcessorService(), reports.Enqueue, StableFor, Poll))
        {
            watch.Start();
            Assert.Equal(1, watch.ActiveRuleCount);
            File.WriteAllBytes(Path.Combine(rule.Folder, "scan.png"), Png());
            WaitFor(() => reports.Any(report => report.Outcome == WatchFolderOutcome.Processed));
        }

        var report = Assert.Single(reports);
        Assert.Equal(Path.Combine(rule.Folder, "scan.png"), report.Path);
        Assert.Single(Directory.GetFiles(rule.OutputFolder));
        Assert.True(File.Exists(report.Path));
        Assert.Single(Directory.GetFiles(rule.Folder));

        using (var again = new WatchFolderService([rule], ledger, new BatchProcessorService(), reports.Enqueue, StableFor, Poll))
        {
            again.Start();
            Thread.Sleep(StableFor * 4);
        }

        Assert.Single(reports);
        Assert.Single(Directory.GetFiles(rule.OutputFolder));
    }

    [Fact]
    public void AFileStillOpenForWriting_WaitsForItsWriter_AndAFileThatFailsIsSkippedWhileTheWatchGoesOn()
    {
        using var temp = TestDirectory.Create();
        var (rule, ledger) = Setup(temp.Path);
        var reports = new ConcurrentQueue<WatchFolderReport>();
        var held = Path.Combine(rule.Folder, "copying.png");

        using (var watch = new WatchFolderService([rule], ledger, new BatchProcessorService(), reports.Enqueue, StableFor, Poll))
        {
            watch.Start();
            using (var writer = new FileStream(held, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                writer.Write(Png());
                writer.Flush();
                File.WriteAllBytes(Path.Combine(rule.Folder, "broken.png"), [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4, 5, 6, 7, 8]);
                WaitFor(() => reports.Any(report => report.Outcome == WatchFolderOutcome.Failed));
                Thread.Sleep(StableFor * 3);
                Assert.DoesNotContain(reports, report => report.Path == held);
            }

            WaitFor(() => reports.Any(report => report.Outcome == WatchFolderOutcome.Processed));
        }

        Assert.Equal(Path.Combine(rule.Folder, "broken.png"), Assert.Single(reports, report => report.Outcome == WatchFolderOutcome.Failed).Path);
        Assert.Equal(held, Assert.Single(reports, report => report.Outcome == WatchFolderOutcome.Processed).Path);
        Assert.Single(Directory.GetFiles(rule.OutputFolder));

        // Output inside the watched folder would be picked up again, so that rule never starts.
        var looping = rule with { OutputFolder = Path.Combine(rule.Folder, "out") };
        var refused = new ConcurrentQueue<WatchFolderReport>();
        using var loop = new WatchFolderService([looping], ledger, new BatchProcessorService(), refused.Enqueue, StableFor, Poll);
        loop.Start();
        Assert.Equal(0, loop.ActiveRuleCount);
        Assert.Equal(WatchFolderOutcome.RuleOff, Assert.Single(refused).Outcome);
    }

    private static (WatchFolderRule Rule, string Ledger) Setup(string root)
    {
        var watched = Directory.CreateDirectory(Path.Combine(root, "scans")).FullName;
        var output = Path.Combine(root, "converted");
        var preset = Path.Combine(root, "preset.json");
        File.WriteAllText(preset, BatchProcessorService.SerializePreset(new BatchProcessorPreset("To JPEG", ".jpg", 85, 0, 0)));
        return (new WatchFolderRule(watched, preset, output), Path.Combine(root, "ledger.txt"));
    }

    private static byte[] Png()
    {
        CodecRuntime.Configure();
        using var image = new MagickImage(MagickColors.SteelBlue, 32, 24);
        return image.ToByteArray(MagickFormat.Png);
    }

    private static void WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The watch never reported.");
            Thread.Sleep(25);
        }
    }
}
