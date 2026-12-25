using System.IO;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class HuginWindowTests
{
    [Fact]
    public void Window_SaysWhereToGetHugin_ThenStepsThroughTheJobAndOpensTheResult()
    {
        using var temp = TestDirectory.Create();
        var bin = HuginRuntimeTests.FakeBin(temp.Path);
        WindowThread.Run(async () =>
        {
            var opened = new List<string>();
            var job = new HuginJob("Stitch", "Joins photos", "Go", HuginRuntime.PanoramaTools, (folder, photos, progress, _) =>
            {
                Assert.Equal(bin, folder);
                progress.Report(new HuginProgress(1, 2, "First"));
                progress.Report(new HuginProgress(2, 2, "Second"));
                return new HuginRunResult(HuginRunStatus.Done, Path.Combine(temp.Path, "a panorama.tif"));
            });
            var window = new HuginWindow(job, [@"C:\photos\a.jpg", @"C:\photos\b.jpg"], opened.Add);
            try
            {
                window.UseFolder(null, Strings.Format(nameof(Strings.HuginNotFoundFormat), HuginRuntime.DownloadPage));
                Assert.Contains(HuginRuntime.DownloadPage, window.StatusText.Text);
                Assert.False(window.StartButton.IsEnabled);

                window.UseFolder(temp.Path, Strings.HuginFolderMissingTools);
                Assert.Equal(Strings.HuginFolderMissingTools, window.StatusText.Text);
                Assert.False(window.StartButton.IsEnabled);

                window.UseFolder(bin, Strings.HuginFolderMissingTools);
                Assert.Equal(Strings.Format(nameof(Strings.HuginReadyFormat), 2), window.StatusText.Text);
                Assert.Equal(["a.jpg", "b.jpg"], window.PhotoList.Items.Cast<string>());
                Assert.True(window.StartButton.IsEnabled);

                await window.StartAsync();

                Assert.Equal(Strings.Format(nameof(Strings.HuginSavedFormat), "a panorama.tif"), window.StatusText.Text);
                Assert.Equal([Path.Combine(temp.Path, "a panorama.tif")], opened);
                Assert.True(window.StartButton.IsEnabled);
            }
            finally
            {
                window.Close();
            }
        });
    }
}
