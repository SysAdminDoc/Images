using System.Diagnostics;
using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class OiioToolRuntimeTests
{
    private static string StagedDirectory => Path.Combine(InstallerScript.RepositoryRoot(), "src", "Images", "Codecs", "OpenImageIO");

    // With the tools staged and the setting on, a DPX and a two-part EXR open through oiiotool
    // (the EXR as two pages), and idiff tells a copy from a changed file with its largest error.
    [Fact]
    public void StagedTools_OpenDpxAndMultiPartExr_AndMeasureDifferences()
    {
        if (!File.Exists(Path.Combine(StagedDirectory, "oiiotool.exe")))
            Assert.Skip("Stage the OpenImageIO tools with scripts/Prepare-OiioBundle.ps1 to run this.");

        using var temp = TestDirectory.Create();
        var dpx = Path.Combine(temp.Path, "plate.dpx");
        var changed = Path.Combine(temp.Path, "plate-graded.dpx");
        var exr = Path.Combine(temp.Path, "render.exr");
        Oiiotool("--pattern", "fill:top=0.1,0.2,0.3:bottom=0.8,0.7,0.6", "64x48", "3", "-d", "uint10", "-o", dpx);
        Oiiotool(dpx, "--addc", "0.05,0,0", "-d", "uint10", "-o", changed);
        Oiiotool("--pattern", "constant:color=1,0.5,0.25", "64x48", "3", "--attrib", "oiio:subimagename", "beauty",
            "--pattern", "constant:color=0.5", "64x48", "1", "--chnames", "Z", "--attrib", "oiio:subimagename", "depth",
            "--siappend", "-d", "half", "-o", exr);

        // Magick.NET alone shows one part of the two.
        Assert.Equal(1, ImageLoader.Load(exr).Pages?.PageCount ?? 1);

        var previousCache = OiioToolRuntime.CacheDirectory;
        OiioToolRuntime.DirectoryOverride = StagedDirectory;
        OiioToolRuntime.CacheDirectory = Path.Combine(temp.Path, "oiio");
        OiioToolRuntime.Enabled = true;
        try
        {
            Assert.True(OiioToolRuntime.Handles(exr));

            var plate = ImageLoader.Load(dpx);
            Assert.StartsWith("OpenImageIO", plate.DecoderUsed);
            Assert.Equal((64, 48), (plate.PixelWidth, plate.PixelHeight));

            var render = ImageLoader.Load(exr);
            Assert.StartsWith("OpenImageIO", render.DecoderUsed);
            Assert.Equal(2, render.Pages?.PageCount);

            Assert.Contains("dpx:Packing", OiioToolRuntime.ReadInfo(dpx));

            var same = OiioToolRuntime.Compare(dpx, dpx);
            Assert.True(same.Passed);

            // 0.05 added to red in 10 bits: the largest error is just over 0.05, in the red channel.
            var graded = OiioToolRuntime.Compare(dpx, changed);
            Assert.False(graded.Passed);
            Assert.Equal(2, graded.ExitCode);
            Assert.InRange(graded.MaxError, 0.045, 0.055);
            Assert.EndsWith("R", graded.MaxErrorAt);
        }
        finally
        {
            OiioToolRuntime.Enabled = false;
            OiioToolRuntime.DirectoryOverride = null;
            OiioToolRuntime.CacheDirectory = previousCache;
        }
    }

    // The setting alone changes nothing: without the staged tools a DPX opens as it always has.
    [Fact]
    public void WithoutTheTools_DpxOpensAsBefore()
    {
        using var temp = TestDirectory.Create();
        var dpx = Path.Combine(temp.Path, "plate.dpx");
        using (var image = new MagickImage(MagickColors.Orange, 16, 12))
            image.Write(dpx, MagickFormat.Dpx);

        OiioToolRuntime.DirectoryOverride = Path.Combine(temp.Path, "no-tools");
        OiioToolRuntime.Enabled = true;
        try
        {
            Assert.False(OiioToolRuntime.IsActive);

            var plate = ImageLoader.Load(dpx);

            Assert.DoesNotContain("OpenImageIO", plate.DecoderUsed);
            Assert.Equal((16, 12), (plate.PixelWidth, plate.PixelHeight));
        }
        finally
        {
            OiioToolRuntime.Enabled = false;
            OiioToolRuntime.DirectoryOverride = null;
        }
    }

    private static void Oiiotool(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(StagedDirectory, "oiiotool.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(30_000), "oiiotool didn't finish.");
        Assert.True(process.ExitCode == 0, error);
    }
}
