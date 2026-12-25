using System.IO;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Localization;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class GmicFiltersWindowTests
{
    [Fact]
    public void Window_SaysHowToAddGmic_ThenPreviewsAndAppliesTheChosenFilter()
    {
        WindowThread.Run(async () =>
        {
            var previews = new List<(string Id, double[] Values)>();
            var applied = new List<(string Id, double[] Values)>();
            var picture = ExportEncoderIntegrationTests.Bitmap(4, 4);
            var window = new GmicFiltersWindow(
                (filter, values, _) =>
                {
                    previews.Add((filter.Id, values));
                    return Task.FromResult(new GmicPreview(picture, new GmicRunResult(GmicRunStatus.Done)));
                },
                (filter, values, _) =>
                {
                    applied.Add((filter.Id, values));
                    return Task.FromResult(new GmicRunResult(GmicRunStatus.Done));
                },
                (path, _) => Task.FromResult<string?>(path.EndsWith("gmic.exe", StringComparison.OrdinalIgnoreCase) ? "4.1.1" : null));
            try
            {
                await window.CheckProgramAsync(null);
                Assert.Equal(Strings.GmicNoProgram, window.StatusText.Text);
                Assert.False(window.FilterList.IsEnabled);
                Assert.False(window.ApplyButton.IsEnabled);

                await window.CheckProgramAsync(@"C:\tools\other.exe");
                Assert.Equal(Strings.GmicNotGmic, window.StatusText.Text);
                Assert.False(window.ApplyButton.IsEnabled);

                await window.CheckProgramAsync(@"C:\tools\gmic\gmic.exe");
                Assert.Equal(Strings.Format(nameof(Strings.GmicVersionFormat), "4.1.1"), window.VersionText.Text);
                Assert.Equal("denoise", window.SelectedFilter?.Id);
                Assert.True(window.ApplyButton.IsEnabled);

                window.FilterList.SelectedItem = window.FilterList.Items.Cast<GmicFilter>().Single(filter => filter.Id == "painting");
                var brush = Assert.Single(window.ParameterList.Items.Cast<GmicParameterRow>());
                Assert.Equal(7, brush.Value);
                brush.Value = 11;
                Assert.Equal("11", brush.ValueText);
                await window.PreviewAsync();

                Assert.Equal("painting", previews[^1].Id);
                Assert.Equal([11], previews[^1].Values);
                Assert.Same(picture, window.PreviewImage.Source);
                Assert.Equal(Strings.Format(nameof(Strings.GmicPreviewReadyFormat), Strings.GmicFilterPainting), window.StatusText.Text);

                await window.ApplyAsync();
                var run = Assert.Single(applied);
                Assert.Equal(("painting", 11.0), (run.Id, Assert.Single(run.Values)));
                Assert.Equal(Strings.Format(nameof(Strings.GmicAppliedFormat), Strings.GmicFilterPainting), window.StatusText.Text);
                Assert.True(window.ApplyButton.IsEnabled);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task Session_PreviewsOnAShrunkCopy_AndAppliesTheFullSizeResultAsAnEditStep()
    {
        using var temp = TestDirectory.Create();
        var image = Path.Combine(temp.Path, "photo.png");
        using (var source = ExportEncoderServiceTests.SolidImage(2048, 1536))
            source.Write(image, MagickFormat.Png);
        var results = Directory.CreateDirectory(Path.Combine(temp.Path, "results")).FullName;
        var runs = new List<(uint Width, double Scale, TimeSpan Limit)>();
        var editStack = new NonDestructiveEditService();
        var painting = GmicRuntime.Filters.Single(filter => filter.Id == "painting");
        var appliedEvents = 0;

        using var session = new GmicFilterSession(
            image,
            editStack,
            () => @"C:\tools\gmic\gmic.exe",
            results,
            (path, filter, values, input, output, scale, limit, _) =>
            {
                Assert.Equal(@"C:\tools\gmic\gmic.exe", path);
                using (var picture = MagickSafeReader.Read(input))
                    runs.Add((picture.Width, scale, limit));
                File.Copy(input, output);
                return new GmicRunResult(GmicRunStatus.Done);
            });
        session.Applied += () => appliedEvents++;

        var token = TestContext.Current.CancellationToken;
        var preview = await session.PreviewAsync(painting, [9], token);
        await session.PreviewAsync(painting, [10], token);

        Assert.Equal(GmicRunStatus.Done, preview.Result.Status);
        Assert.Equal(1024, Assert.IsAssignableFrom<BitmapSource>(preview.Image).PixelWidth);
        Assert.All(runs, run => Assert.Equal((1024u, 0.5), (run.Width, run.Scale)));

        var result = await session.ApplyAsync(painting, [9], token);

        Assert.Equal(GmicRunStatus.Done, result.Status);
        Assert.Equal((2048u, 1.0, TimeSpan.FromMinutes(10)), runs[^1]);
        Assert.Equal(1, appliedEvents);
        var step = Assert.Single(NonDestructiveEditService.GetOperations(editStack.LoadSnapshot(image)));
        Assert.Equal(FilterPluginService.OperationKind, step.Kind);
        Assert.Equal(Strings.Format(nameof(Strings.GmicStepLabelFormat), Strings.GmicFilterPainting), step.Label);
        Assert.Equal("kuwahara 9", step.Parameters["command"]);
        Assert.True(File.Exists(Path.Combine(results, step.Parameters["result"])));
    }
}
