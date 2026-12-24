using System.Diagnostics;
using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class BioFormatsBridgeTests
{
    // Without the tools set, a microscopy file has to say what's missing, and nothing may start or
    // land in the conversion cache.
    [Fact]
    public void MicroscopyFile_WithoutTools_SaysBioFormatsIsNeededAndRunsNothing()
    {
        using var temp = TestDirectory.Create();
        var cache = Path.Combine(temp.Path, "bioformats");
        var path = temp.WriteFile("cells.czi", "ZISRAWFILE not really");
        var previousCache = BioFormatsBridge.CacheDirectory;
        BioFormatsBridge.CacheDirectory = cache;
        try
        {
            BioFormatsBridge.Configure(null, null);

            var error = Assert.Throws<InvalidOperationException>(() => ImageLoader.Load(path));

            Assert.Contains("needs Bio-Formats tools", error.Message);
            Assert.Contains("cells.czi", error.Message);
            Assert.False(Directory.Exists(cache));
            Assert.Contains(".czi", DirectoryNavigator.SupportedExtensions);
            Assert.Equal(BioFormatsToolsState.NotSet, BioFormatsBridge.State);
        }
        finally
        {
            BioFormatsBridge.CacheDirectory = previousCache;
        }
    }

    // A conversion that never finishes has to be stopped at the limit, not left running.
    [Fact]
    public void HungConversion_IsStoppedAtTheLimit()
    {
        var ping = Path.Combine(Environment.SystemDirectory, "PING.EXE");
        var start = new ProcessStartInfo(ping)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-n", "60", "127.0.0.1" })
            start.ArgumentList.Add(argument);

        var stopwatch = Stopwatch.StartNew();
        var result = BioFormatsBridge.RunConversion(start, TimeSpan.FromSeconds(1));

        Assert.True(result.TimedOut);
        Assert.InRange(stopwatch.Elapsed.TotalSeconds, 0.5, 15);
    }

    // Needs a real bftools folder, a Java runtime and a CZI sample, so it runs only when they're named.
    [Fact]
    public void CziSample_WithToolsSet_OpensAsOmeTiffPages()
    {
        var tools = Environment.GetEnvironmentVariable("IMAGES_TEST_BFTOOLS");
        var java = Environment.GetEnvironmentVariable("IMAGES_TEST_JAVA");
        var sample = Environment.GetEnvironmentVariable("IMAGES_TEST_CZI");
        if (string.IsNullOrEmpty(tools) || string.IsNullOrEmpty(java) || string.IsNullOrEmpty(sample) || !File.Exists(sample))
            Assert.Skip("Set IMAGES_TEST_BFTOOLS, IMAGES_TEST_JAVA and IMAGES_TEST_CZI to run the Bio-Formats conversion.");

        using var temp = TestDirectory.Create();
        var previousCache = BioFormatsBridge.CacheDirectory;
        BioFormatsBridge.CacheDirectory = Path.Combine(temp.Path, "bioformats");
        try
        {
            BioFormatsBridge.Configure(tools, java);
            Assert.Equal(BioFormatsToolsState.Ready, BioFormatsBridge.State);

            var result = ImageLoader.Load(sample);

            Assert.Contains("Bio-Formats", result.DecoderUsed);
            Assert.True(result.PixelWidth > 0 && result.PixelHeight > 0);
            // CD_s_1_t_3_c_2_z_5.czi holds 3 time points x 2 channels x 5 slices.
            var converted = Assert.Single(Directory.GetFiles(BioFormatsBridge.CacheDirectory, "*.ome.tif"));
            if (Path.GetFileName(sample).StartsWith("CD_s_1_t_3_c_2_z_5", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal(30, result.Pages?.PageCount);
                // Bio-Formats' OME-XML is what the channel, slice and time controls read.
                var stack = StackDimensionReader.TryRead(converted, 30);
                Assert.NotNull(stack);
                Assert.Equal((2, 5, 3), (stack.Channels, stack.Slices, stack.Frames));
            }
        }
        finally
        {
            BioFormatsBridge.Configure(null, null);
            BioFormatsBridge.CacheDirectory = previousCache;
        }
    }
}
