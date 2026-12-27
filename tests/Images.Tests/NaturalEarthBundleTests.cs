using System.IO;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

// V140-241: a release carries the photo map's shapes, checked against their pins and listed by hash.
public sealed class NaturalEarthBundleTests
{
    [Fact]
    public void MapShapeRows_ListEachStagedShapeWithItsHash_AndMarkTheMissingOnesNotBundled()
    {
        using var temp = TestDirectory.Create();
        var land = Path.Combine(temp.Path, NaturalEarthShapes.LandFile);
        File.WriteAllText(land, "staged land shapes");
        File.WriteAllText(Path.Combine(temp.Path, "ne_50m_land.VERSION.txt"), "5.1.1\r\n");

        var rows = CodecCapabilityService.MapShapeRows(temp.Path).ToList();

        Assert.Equal(3, rows.Count);
        var landRow = Assert.Single(rows, row => row.Name == "Map shapes: ne_50m_land");
        Assert.Equal("5.1.1", landRow.Version);
        Assert.Equal(land, landRow.Path);
        Assert.Equal(ExportEncoderRuntimeTests.Sha256Of(land), landRow.Sha256);
        Assert.Equal(Strings.CodecOKTheMapDrawsThisLayer, landRow.AdvisoryStatus);
        var borders = Assert.Single(rows, row => row.Name == "Map shapes: ne_50m_admin_0_boundary_lines_land");
        Assert.Equal(Strings.CodecNotBundled, borders.Version);
        Assert.Null(borders.Sha256);
        Assert.Equal(Strings.CodecUnavailableMapShowsPinsOnly, borders.AdvisoryStatus);
    }

    [Fact]
    public async Task VerifyOnly_FailsWithoutTheShapes_AndBothReleaseGatesRunIt()
    {
        using var temp = TestDirectory.Create();
        var root = ExportEncoderRuntimeTests.RepositoryRoot();
        var script = Path.Combine(root, "scripts", "Prepare-NaturalEarthBundle.ps1");

        var result = await EncoderBundleScriptTests.RunPowerShellAsync(script, "-VerifyOnly", "-Destination", Path.Combine(temp.Path, "NaturalEarth"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("ne_50m_land.shp", result.Output, StringComparison.Ordinal);
        foreach (var gate in new[] { "Test-ReleaseReadiness.ps1", "Test-ReleaseDiagnostics.ps1" })
        {
            var text = File.ReadAllText(Path.Combine(root, "scripts", gate));
            Assert.Contains("Prepare-NaturalEarthBundle.ps1", text, StringComparison.Ordinal);
            Assert.Contains(@"-VerifyOnly -Destination (Join-Path $", text, StringComparison.Ordinal);
            Assert.Contains(@"""Codecs\NaturalEarth""", text, StringComparison.Ordinal);
        }
    }
}
