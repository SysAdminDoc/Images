using ImageMagick;
using Images.Services;

namespace Images.Tests;

// V30-24: runs against the TWAIN Working Group's sample data source (twainds.win64.installer.msi
// from twain-samples v2.5.0) when it is installed; no scanner hardware is involved.
public sealed class ScanServiceTests
{
    [Fact]
    public async Task SampleSourceScansAPageWithoutItsDialog()
    {
        if (!ScanService.ScannerSoftwareInstalled)
            Assert.Skip("The 64-bit TWAIN data source manager (TWAINDSM.dll) is not installed.");
        var sample = ScanService.ListSources().FirstOrDefault(source => source.Name.Contains("Software Scan", StringComparison.OrdinalIgnoreCase));
        if (sample is null)
            Assert.Skip("The TWAIN sample data source is not installed.");

        var result = await ScanService.ScanAsync(sample.Name, showDriverUi: false, IntPtr.Zero, TestContext.Current.CancellationToken);

        Assert.True(result.Status == ScanStatus.Scanned, $"{result.Status}: {result.Message}");
        using var image = new MagickImage(result.Image!);
        Assert.True(image.Width > 100 && image.Height > 100, $"{image.Width}x{image.Height}");
    }
}
