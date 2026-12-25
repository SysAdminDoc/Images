using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class MacroActionServiceTests
{
    [Fact]
    public void SerializeAndParse_RoundTripsInspectablePlan()
    {
        var plan = new MacroActionPlan(
            "Test macro",
            [
                new MacroActionStep("strip-gps", new Dictionary<string, string>()),
                new MacroActionStep(
                    "export-copy",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["extension"] = ".webp",
                        ["quality"] = "80"
                    })
            ]);

        var parsed = MacroActionService.Parse(MacroActionService.Serialize(plan));

        Assert.Equal("Test macro", parsed.Name);
        Assert.Equal(2, parsed.Actions.Count);
        Assert.Equal("export-copy", parsed.Actions[1].Kind);
        Assert.Equal("80", parsed.Actions[1].Parameters["quality"]);
    }

    [Fact]
    public void TryParse_WhenActionsAreNull_ReturnsActionableValidationError()
    {
        var parsed = MacroActionService.TryParse("{\"name\":\"Bad\",\"actions\":null}", out _, out var error);

        Assert.False(parsed);
        Assert.Contains("actions array", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_WhenActionsContainNull_IgnoresMalformedEntry()
    {
        var plan = MacroActionService.Parse(
            "{\"name\":\"Mixed\",\"actions\":[null,{\"kind\":\"strip-gps\",\"parameters\":null}]}");

        var action = Assert.Single(plan.Actions);
        Assert.Equal("strip-gps", action.Kind);
        Assert.Empty(action.Parameters);
    }

    [Fact]
    public void Parse_WhenActionCountExceedsLimit_RejectsPlan()
    {
        var actions = string.Join(',', Enumerable.Repeat("{\"kind\":\"strip-gps\",\"parameters\":{}}", MacroActionService.MaxImportedActions + 1));

        var error = Assert.Throws<System.Text.Json.JsonException>(() =>
            MacroActionService.Parse($"{{\"name\":\"Too many\",\"actions\":[{actions}]}}"));

        Assert.Contains("action limit", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Run_ExportCopyResizeAndRenamePattern_ProducesCollisionSafeOutput()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImage(temp.Path, "source.png", 16, 8);
        var output = Directory.CreateDirectory(Path.Combine(temp.Path, "out")).FullName;
        var plan = new MacroActionPlan(
            "Export and rename",
            [
                new MacroActionStep(
                    "export-copy",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["extension"] = ".jpg",
                        ["quality"] = "85",
                        ["maxWidth"] = "8"
                    }),
                new MacroActionStep(
                    "rename-pattern",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["pattern"] = "batch-{index}-{name}"
                    })
            ]);

        var result = new MacroActionService().Run(
            plan,
            [source],
            new MacroRunOptions(output, DryRun: false));

        var item = Assert.Single(result.Items);
        Assert.True(item.Success);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(item.FinalPath));
        Assert.EndsWith("batch-001-source.jpg", item.FinalPath, StringComparison.OrdinalIgnoreCase);

        using var exported = new MagickImage(item.FinalPath);
        Assert.Equal((uint)8, exported.Width);
        Assert.Equal((uint)4, exported.Height);
    }

    [Fact]
    public void Run_RenamePattern_IsRecordedAndUndoneAsOneStep()
    {
        using var temp = TestDirectory.Create();
        var first = WriteImage(temp.Path, "first.png", 4, 4);
        var second = WriteImage(temp.Path, "second.png", 4, 4);
        File.WriteAllText(Path.Combine(temp.Path, "first.xmp"), "<x:xmpmeta />");
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var macro = new MacroActionService(new SettingsService(Path.Combine(temp.Path, "settings.db")), recovery);

        var run = macro.Run(RenamePlan("trip-{index}"), [first, second], new MacroRunOptions(null, DryRun: false));

        Assert.All(run.Items, item => Assert.True(item.Success, item.Error));
        Assert.Equal(2, run.Renames.Count);
        Assert.True(File.Exists(Path.Combine(temp.Path, "trip-001.xmp")));
        Assert.Equal(2, recovery.ListRecent().Count(record => record.Kind == RecoveryOperationKind.Rename));

        var undo = macro.UndoRenames(run);

        Assert.Equal(new MacroUndoResult(2, 0), undo);
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.True(File.Exists(Path.Combine(temp.Path, "first.xmp")));
        Assert.False(File.Exists(Path.Combine(temp.Path, "trip-001.png")));
    }

    [Fact]
    public void Run_RenamePattern_SidecarThatCannotMove_RollsThePhotoBack()
    {
        using var temp = TestDirectory.Create();
        var photo = WriteImage(temp.Path, "photo.png", 4, 4);
        var sidecar = Path.Combine(temp.Path, "photo.xmp");
        File.WriteAllText(sidecar, "<x:xmpmeta />");
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var macro = new MacroActionService(new SettingsService(Path.Combine(temp.Path, "settings.db")), recovery);

        MacroRunResult run;
        using (File.Open(sidecar, FileMode.Open, FileAccess.Read, FileShare.Read))
            run = macro.Run(RenamePlan("moved-{name}"), [photo], new MacroRunOptions(null, DryRun: false));

        var item = Assert.Single(run.Items);
        Assert.False(item.Success);
        Assert.Empty(run.Renames);
        Assert.True(File.Exists(photo));
        Assert.True(File.Exists(sidecar));
        Assert.False(File.Exists(Path.Combine(temp.Path, "moved-photo.png")));
    }

    [Fact]
    public void ACanceledRun_KeepsWhatItDid_AndItsUndoRevertsExactlyThat()
    {
        using var temp = TestDirectory.Create();
        var sources = Enumerable.Range(0, 10).Select(i => WriteImage(temp.Path, $"p{i}.png", 4, 4)).ToArray();
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var macro = new MacroActionService(new SettingsService(Path.Combine(temp.Path, "settings.db")), recovery);
        using var cancel = new CancellationTokenSource();

        var run = macro.Run(
            RenamePlan("trip-{index}"), sources, new MacroRunOptions(null, DryRun: false), cancel.Token,
            new SynchronousProgress(done => { if (done == 3) cancel.Cancel(); }));

        Assert.True(run.Canceled);
        Assert.Equal(3, run.Items.Count);
        Assert.Equal(3, run.Renames.Count);
        Assert.True(File.Exists(Path.Combine(temp.Path, "trip-003.png")));
        Assert.True(File.Exists(sources[3]));

        Assert.Equal(new MacroUndoResult(3, 0), macro.UndoRenames(run));
        Assert.All(sources, source => Assert.True(File.Exists(source)));
    }

    private sealed class SynchronousProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    private static MacroActionPlan RenamePlan(string pattern)
        => new(
            "Rename",
            [
                new MacroActionStep(
                    "rename-pattern",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["pattern"] = pattern })
            ]);

    // V140-174: the folder is left for the preview to make, so the test can see one that's made.
    [Fact]
    public void Run_DryRun_DoesNotWriteOutput()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImage(temp.Path, "source.png", 4, 4);
        var output = Path.Combine(temp.Path, "out");

        var result = new MacroActionService().Run(
            MacroActionPlan.Default,
            [source],
            new MacroRunOptions(output, DryRun: true));
        var beside = new MacroActionService().Run(MacroActionPlan.Default, [source], new MacroRunOptions(null, DryRun: true));

        var item = Assert.Single(result.Items);
        Assert.True(item.Success);
        Assert.True(Assert.Single(beside.Items).Success);
        Assert.Contains(item.Messages, message => message.Contains("Would export", StringComparison.OrdinalIgnoreCase));
        Assert.False(Directory.Exists(output));
        Assert.False(Directory.Exists(Path.Combine(temp.Path, "Images macro output")));
    }

    [Theory]
    [InlineData("strip-gps", "a.gif")]
    [InlineData("strip-metadata", "a.webp")]
    [InlineData("strip-gps", "a.tif")]
    public void Run_StripInPlace_KeepsEveryFrame(string kind, string name)
    {
        using var temp = TestDirectory.Create();
        var path = MultiFrameSamples.Write(temp.Path, name);
        var timeline = MultiFrameSamples.ReadTimeline(path);

        var result = new MacroActionService().Run(
            new MacroActionPlan("Clean", [new MacroActionStep(kind, new Dictionary<string, string>())]),
            [path],
            new MacroRunOptions(temp.Path, DryRun: false));

        Assert.True(Assert.Single(result.Items).Success);
        Assert.False(MultiFrameSamples.HasLocation(path));
        Assert.Equal(timeline, MultiFrameSamples.ReadTimeline(path));
    }

    [Fact]
    public void Run_StripThatWouldLoseFrames_FailsAndLeavesTheFileAlone()
    {
        using var temp = TestDirectory.Create();
        var path = MultiFrameSamples.WriteAnimatedPng(temp.Path, "moving.png");
        var before = File.ReadAllBytes(path);

        var result = new MacroActionService().Run(
            new MacroActionPlan("Clean", [new MacroActionStep("strip-gps", new Dictionary<string, string>())]),
            [path],
            new MacroRunOptions(temp.Path, DryRun: false));

        var item = Assert.Single(result.Items);
        Assert.False(item.Success);
        Assert.Equal(Images.Localization.Strings.InPlaceEditFrames, item.Error);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    private static string WriteImage(string folder, string name, uint width, uint height)
    {
        var path = Path.Combine(folder, name);
        using var image = new MagickImage(MagickColors.Red, width, height)
        {
            Format = MagickFormat.Png
        };
        image.Write(path);
        return path;
    }

    [Fact]
    public void Run_StripInPlace_KeepsACopyThatRecoveryCenterPutsBack()
    {
        using var temp = TestDirectory.Create();
        var path = MultiFrameSamples.Write(temp.Path, "a.gif");
        var before = File.ReadAllBytes(path);
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));

        var result = new MacroActionService(settings, recovery).Run(
            new MacroActionPlan("Clean", [new MacroActionStep("strip-gps", new Dictionary<string, string>())]),
            [path],
            new MacroRunOptions(temp.Path, DryRun: false));

        Assert.True(Assert.Single(result.Items).Success);
        Assert.NotEqual(before, File.ReadAllBytes(path));
        var record = Assert.Single(recovery.ListRecent());
        Assert.True(record.CanRestoreNow);

        var restore = recovery.Restore(record.Id);

        Assert.Equal(RecoveryRestoreStatus.Restored, restore.Status);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Contains(recovery.ListRecent(), undo => undo.Id != record.Id && undo.CanRestoreNow);
    }
}
