using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

// One test here opens a window on the shared Application, so the class runs with the other window tests.
[Collection("WpfSmoke")]
public sealed class BatchRenameTests
{
    // V140-59: the preview marks a taken name and a missing capture date before anything changes,
    // the RAW partner and the sidecar follow their photo, and one undo puts the whole run back.
    [Fact]
    public void PatternRun_PlansThenRenamesPartnersAndSidecarsAsOneUndoStep()
    {
        using var temp = TestDirectory.Create();
        var first = WriteJpeg(temp.Path, "a.jpg");
        var raw = Path.Combine(temp.Path, "a.cr2");
        File.WriteAllBytes(raw, [1, 2, 3]);
        File.WriteAllText(Path.Combine(temp.Path, "a.xmp"), "<x:xmpmeta />");
        var second = WriteJpeg(temp.Path, "b.jpg");
        var bystander = WriteJpeg(temp.Path, "shoot_002.jpg");
        var renames = new RenameService(new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery")));

        var plan = BatchRenamePlanner.Plan([first, second], "shoot_{counter}", new RenameCounter(1, 3), RenamePattern.ReadFacts);

        Assert.Equal(["shoot_001.jpg", "shoot_002 (2).jpg"], plan.Select(row => row.NewName));
        Assert.Equal(Path.Combine(temp.Path, "shoot_001.cr2"), plan[0].PartnerTargetPath);
        Assert.False(plan[0].Collision);
        Assert.True(plan[1].Collision);
        Assert.All(plan, row => Assert.True(row.UsedModifiedDate));

        var entry = renames.CommitBatch(BatchRenamePlanner.Moves(plan));

        Assert.NotNull(entry);
        Assert.Equal(3, entry.Batch!.Count);
        Assert.Single(renames.UndoHistory);
        Assert.True(File.Exists(Path.Combine(temp.Path, "shoot_001.jpg")));
        Assert.True(File.Exists(Path.Combine(temp.Path, "shoot_001.cr2")));
        Assert.True(File.Exists(Path.Combine(temp.Path, "shoot_001.xmp")));
        Assert.True(File.Exists(Path.Combine(temp.Path, "shoot_002 (2).jpg")));

        renames.Revert(entry);

        Assert.True(File.Exists(first));
        Assert.True(File.Exists(raw));
        Assert.True(File.Exists(Path.Combine(temp.Path, "a.xmp")));
        Assert.True(File.Exists(second));
        Assert.True(File.Exists(bystander));
        Assert.Empty(renames.UndoHistory);
    }

    // V140-169: a sidecar left behind at a target name is a taken name, so the run goes around it
    // instead of throwing on the sidecar move and rolling every rename back.
    [Fact]
    public void PatternRun_PlansAroundALeftoverSidecar_AndCompletes()
    {
        using var temp = TestDirectory.Create();
        var photo = WriteJpeg(temp.Path, "a.jpg");
        File.WriteAllText(photo + ".xmp", "<x:xmpmeta>mine</x:xmpmeta>");
        var leftover = Path.Combine(temp.Path, "trip_001.jpg.xmp");
        File.WriteAllText(leftover, "<x:xmpmeta>someone else's</x:xmpmeta>");
        var renames = new RenameService(new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery")));

        var plan = BatchRenamePlanner.Plan([photo], "trip_{counter}", new RenameCounter(1, 3), RenamePattern.ReadFacts);

        Assert.Equal("trip_001 (2).jpg", Assert.Single(plan).NewName);
        Assert.True(plan[0].Collision);
        Assert.NotNull(renames.CommitBatch(BatchRenamePlanner.Moves(plan)));
        Assert.Equal("<x:xmpmeta>mine</x:xmpmeta>", File.ReadAllText(Path.Combine(temp.Path, "trip_001 (2).jpg.xmp")));
        Assert.Equal("<x:xmpmeta>someone else's</x:xmpmeta>", File.ReadAllText(leftover));
    }

    [Fact]
    public void PatternRun_SwapsTwoNamesThroughATemporaryName()
    {
        using var temp = TestDirectory.Create();
        var x = Path.Combine(temp.Path, "x.jpg");
        var y = Path.Combine(temp.Path, "y.jpg");
        File.WriteAllText(x, "was x");
        File.WriteAllText(y, "was y");
        var renames = new RenameService(new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery")));

        var entry = renames.CommitBatch([(x, y), (y, x)]);

        Assert.Equal("was x", File.ReadAllText(y));
        Assert.Equal("was y", File.ReadAllText(x));
        Assert.Equal(2, Directory.GetFiles(temp.Path, "*.jpg").Length);

        renames.Revert(entry!);
        Assert.Equal("was x", File.ReadAllText(x));
        Assert.Equal("was y", File.ReadAllText(y));
    }

    // V140-59: renaming 1,000 files from the window never holds its thread for more than 50 ms.
    [Fact]
    public void RenameWindow_RenamesAThousandFilesWithoutPausingTheWindow()
    {
        using var temp = TestDirectory.Create();
        byte[] jpeg;
        using (var image = new MagickImage(MagickColors.Red, 4, 4))
            jpeg = image.ToByteArray(MagickFormat.Jpeg);
        var photos = Enumerable.Range(0, 1000).Select(i =>
        {
            var path = Path.Combine(temp.Path, $"img{i:D4}.jpg");
            File.WriteAllBytes(path, jpeg);
            return path;
        }).ToList();
        var renames = new RenameService(new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery")));

        WindowThread.Run(async () =>
        {
            var window = new RenamePatternWindow(photos, renames);
            window.Show();
            window.Pattern = "trip_{counter}";
            await window.RefreshPreviewAsync();
            var waited = Stopwatch.StartNew();
            while (window.Plan.Count(row => row.Changed) < 1000 && waited.Elapsed < TimeSpan.FromSeconds(60))
                await Task.Delay(50);

            // Measures from the click to the Renamed event, counting the operation that is
            // running when the hooks go on. Closing the window afterwards is teardown, not renaming.
            var dispatcher = Dispatcher.CurrentDispatcher;
            var running = new Stopwatch();
            var longest = TimeSpan.Zero;
            DispatcherHookEventHandler started = (_, _) => running.Restart();
            DispatcherHookEventHandler completed = (_, _) =>
            {
                if (running.Elapsed > longest)
                    longest = running.Elapsed;
            };
            void Unhook()
            {
                dispatcher.Hooks.OperationStarted -= started;
                dispatcher.Hooks.OperationCompleted -= completed;
            }
            window.Renamed += (_, _) =>
            {
                completed(dispatcher, null!);
                Unhook();
            };
            dispatcher.Hooks.OperationStarted += started;
            dispatcher.Hooks.OperationCompleted += completed;
            running.Start();
            RenameService.UndoEntry? entry;
            try
            {
                entry = await window.RenameAsync();
            }
            finally
            {
                Unhook();
            }

            Assert.NotNull(entry);
            Assert.Equal(1000, entry.Batch!.Count);
            Assert.True(File.Exists(Path.Combine(temp.Path, "trip_1000.jpg")));
            Assert.True(longest < TimeSpan.FromMilliseconds(50), $"The window's thread was held for {longest.TotalMilliseconds:F0} ms.");
        }, TimeSpan.FromMinutes(5));
    }

    private static string WriteJpeg(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        using var image = new MagickImage(MagickColors.Gray, 8, 8);
        image.Write(path, MagickFormat.Jpeg);
        return path;
    }
}
