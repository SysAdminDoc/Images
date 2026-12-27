using System.Collections.Concurrent;
using System.IO;
using ImageMagick;
using Images.Localization;
using Images.Services;
using Images.ViewModels;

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

    // V140-252: PostScript named .jpg is skipped by its first bytes before anything reads it, so no
    // decoder (and so no Ghostscript) runs for it, and the picture beside it is still converted.
    [Fact]
    public void PostScriptNamedAsAJpeg_IsSkippedUnread_WhileThePictureBesideItIsConverted()
    {
        using var temp = TestDirectory.Create();
        var (rule, ledger) = Setup(temp.Path);
        var reports = new ConcurrentQueue<WatchFolderReport>();
        var reads = new ConcurrentQueue<string>();
        var batch = new BatchProcessorService(readSource: path =>
        {
            reads.Enqueue(path);
            return BatchProcessorService.ReadSource(path);
        });
        var disguised = Path.Combine(rule.Folder, "invoice.jpg");
        var scan = Path.Combine(rule.Folder, "scan.png");

        using (var watch = new WatchFolderService([rule], ledger, batch, reports.Enqueue, StableFor, Poll))
        {
            watch.Start();
            File.WriteAllText(disguised, PostScript);
            File.WriteAllBytes(scan, Png());
            WaitFor(() => reports.Count >= 2);
        }

        var skipped = Assert.Single(reports, report => report.Path == disguised);
        Assert.Equal(WatchFolderOutcome.Failed, skipped.Outcome);
        Assert.Equal(Strings.Format(nameof(Strings.WatchFolderHeldDetailFormat), "PS"), skipped.Detail);
        Assert.Equal(WatchFolderOutcome.Processed, Assert.Single(reports, report => report.Path == scan).Outcome);
        Assert.Equal(new[] { scan }, reads);
        Assert.Single(Directory.GetFiles(rule.OutputFolder));
        Assert.Contains("\theld\t", File.ReadAllText(ledger), StringComparison.Ordinal);
    }

    // V140-252: the app's watch reads each picture in the decode host, depth and all, so the result is
    // the one a read in this process gives; the host itself refuses a disguised document too.
    [Fact]
    public void AWatchedPicture_IsReadInTheDecodeHost_AndConvertsAsItWouldHere()
    {
        using var temp = TestDirectory.Create();
        var toPng = new BatchProcessorPreset("To PNG", ".png", 85, 0, 0);
        var (rule, ledger) = Setup(temp.Path, toPng);
        var source = Path.Combine(temp.Path, "deep.png");
        File.WriteAllBytes(source, DeepPng());
        using var pool = new DecodeHostPool(DecodeHostTests.HostPath(), maxHosts: 1, deadline: DecodeHostPool.ViewDeadline);
        var requests = 0;
        pool.RequestSent += _ => Interlocked.Increment(ref requests);
        var reports = new ConcurrentQueue<WatchFolderReport>();

        using (var watch = new WatchFolderService([rule], ledger, WatchFolderHost.CreateBatch(pool), reports.Enqueue, StableFor, Poll))
        {
            watch.Start();
            File.Copy(source, Path.Combine(rule.Folder, "deep.png"));
            WaitFor(() => !reports.IsEmpty);
        }

        var report = Assert.Single(reports);
        Assert.True(report.Outcome == WatchFolderOutcome.Processed, report.Detail);
        Assert.Equal(1, requests);
        var here = new BatchProcessorService().Run([source], toPng, Path.Combine(temp.Path, "here"), dryRun: false).Items.Single();
        Assert.True(here.Success, here.Error);
        using (var fromHost = MagickSafeReader.Read(Assert.Single(Directory.GetFiles(rule.OutputFolder))))
        using (var fromHere = MagickSafeReader.Read(here.FinalPath))
        {
            Assert.Equal(16u, fromHere.Depth);
            Assert.Equal(fromHere.Depth, fromHost.Depth);
            using var hostPixels = fromHost.GetPixels();
            using var herePixels = fromHere.GetPixels();
            Assert.Equal(herePixels.ToShortArray(PixelMapping.RGB), hostPixels.ToShortArray(PixelMapping.RGB));
        }

        var disguised = temp.WriteFile("disguised.png", PostScript);
        var refused = Assert.Throws<DecodeHostException>(() => pool.ReadSource(disguised, background: true));
        Assert.StartsWith(nameof(BackgroundDecodeRefusedException) + ":", refused.Message, StringComparison.Ordinal);
    }

    // V140-253: two Images processes share one data folder, so they share one watch. A file dropped
    // in is converted once, a change made anywhere wakes the owner, and when the owner goes the other
    // takes over. A named mutex belongs to a thread, so two owners in one process stand in for two.
    [Fact]
    public void TwoOwnersOfOneWatch_ConvertADroppedFileOnce_AndTheOtherTakesOverWhenTheFirstEnds()
    {
        using var temp = TestDirectory.Create();
        var (rule, ledger) = Setup(temp.Path);
        var reports = new ConcurrentQueue<WatchFolderReport>();
        var name = @"Local\Images.Tests.WatchFolders." + Guid.NewGuid().ToString("N");
        var refreshes = new int[2];
        var watches = new WatchFolderService?[2];
        WatchFolderOwner Owner(int index) => new(
            name,
            refresh: () =>
            {
                Interlocked.Increment(ref refreshes[index]);
                if (watches[index] is null)
                {
                    var watch = new WatchFolderService([rule], ledger, new BatchProcessorService(), reports.Enqueue, StableFor, Poll);
                    watch.Start();
                    watches[index] = watch;
                }
            },
            release: () =>
            {
                watches[index]?.Dispose();
                watches[index] = null;
            });

        var first = Owner(0);
        try
        {
            WaitFor(() => first.Owns && watches[0] is not null);
            using var second = Owner(1);
            File.WriteAllBytes(Path.Combine(rule.Folder, "one.png"), Png());
            WaitFor(() => reports.Any(report => report.Outcome == WatchFolderOutcome.Processed));
            Thread.Sleep(StableFor * 4);
            Assert.Single(reports);
            Assert.Single(Directory.GetFiles(rule.OutputFolder));
            Assert.False(second.Owns);
            Assert.Equal(0, Volatile.Read(ref refreshes[1]));

            WatchFolderOwner.SignalChanged(name);
            WaitFor(() => Volatile.Read(ref refreshes[0]) == 2);

            first.Dispose();
            WaitFor(() => second.Owns && watches[1] is not null);
            Assert.Null(watches[0]);
            File.WriteAllBytes(Path.Combine(rule.Folder, "two.png"), Png());
            WaitFor(() => reports.Count(report => report.Outcome == WatchFolderOutcome.Processed) == 2);
            Thread.Sleep(StableFor * 2);
            Assert.Equal(2, reports.Count);
            Assert.Equal(2, Directory.GetFiles(rule.OutputFolder).Length);
        }
        finally
        {
            first.Dispose();
        }
    }

    // V140-253: a rule that can't start is turned off alone; the rule after it still runs, and the
    // Settings row says why the other is off.
    [Fact]
    public void ARuleThatCantStart_IsTurnedOffAlone_WhileTheNextRuleRuns_AndSettingsSaysWhy()
    {
        using var temp = TestDirectory.Create();
        var (good, ledger) = Setup(temp.Path);
        var blocker = temp.WriteFile("not-a-folder");
        var unmakeable = good with { Folder = Directory.CreateDirectory(Path.Combine(temp.Path, "inbox")).FullName, OutputFolder = Path.Combine(blocker, "out") };
        var presetGone = good with { Folder = Directory.CreateDirectory(Path.Combine(temp.Path, "drop")).FullName, PresetPath = Path.Combine(temp.Path, "deleted.json") };
        var reports = new ConcurrentQueue<WatchFolderReport>();

        using (var watch = new WatchFolderService([unmakeable, presetGone, good], ledger, new BatchProcessorService(), reports.Enqueue, StableFor, Poll))
        {
            watch.Start();
            Assert.Equal(1, watch.ActiveRuleCount);
            Assert.False(string.IsNullOrEmpty(watch.ProblemFor(unmakeable)));
            Assert.Contains("deleted.json", watch.ProblemFor(presetGone), StringComparison.Ordinal);
            Assert.Null(watch.ProblemFor(good));
            File.WriteAllBytes(Path.Combine(good.Folder, "scan.png"), Png());
            WaitFor(() => reports.Any(report => report.Outcome == WatchFolderOutcome.Processed));
        }

        Assert.Equal(2, reports.Count(report => report.Outcome == WatchFolderOutcome.RuleOff));
        Assert.Single(Directory.GetFiles(good.OutputFolder));

        var row = new WatchFolderRow(presetGone);
        Assert.True(row.HasProblem);
        Assert.Equal(Strings.Format(nameof(Strings.SettingsWatchFolderOffFormat), presetGone.Problem()), row.ProblemText);
        Assert.Contains("deleted.json", row.ProblemText, StringComparison.Ordinal);
        Assert.False(new WatchFolderRow(good).HasProblem);
    }

    private const string PostScript = "%!PS-Adobe-3.0\n0 0 moveto 100 100 lineto stroke showpage\n";

    private static (WatchFolderRule Rule, string Ledger) Setup(string root, BatchProcessorPreset? preset = null)
    {
        var watched = Directory.CreateDirectory(Path.Combine(root, "scans")).FullName;
        var output = Path.Combine(root, "converted");
        var presetPath = Path.Combine(root, "preset.json");
        File.WriteAllText(presetPath, BatchProcessorService.SerializePreset(preset ?? new BatchProcessorPreset("To JPEG", ".jpg", 85, 0, 0)));
        return (new WatchFolderRule(watched, presetPath, output), Path.Combine(root, "ledger.txt"));
    }

    // A 16-bit gradient built from raw pixels, so the read back shows whether the depth survived.
    private static byte[] DeepPng()
    {
        CodecRuntime.Configure();
        const uint width = 48, height = 32;
        var samples = new ushort[width * height * 3];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = (ushort)(i * 977 % 65536);
        using var image = new MagickImage();
        image.ReadPixels(System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan()).ToArray(), new PixelReadSettings(width, height, StorageType.Short, PixelMapping.RGB));
        image.Depth = 16;
        return image.ToByteArray(MagickFormat.Png);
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
