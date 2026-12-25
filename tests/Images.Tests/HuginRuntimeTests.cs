using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class HuginRuntimeTests
{
    [Fact]
    public void StitchPanorama_RunsTheChainInOrderOnNumberedCopies_AndStopsWhenNothingOverlaps()
    {
        using var temp = TestDirectory.Create();
        var bin = FakeBin(temp.Path);
        var photos = new[] { WriteJpeg(temp.Path, "left, one.jpg"), WriteJpeg(temp.Path, "right.jpg") };
        var calls = new List<(string Tool, string[] Arguments)>();
        HuginRuntime.RunDirectory = Directory.CreateDirectory(Path.Combine(temp.Path, "runs")).FullName;
        try
        {
            BoundedProcessResult Fake(string exe, IReadOnlyList<string> arguments, string folder, TimeSpan limit, CancellationToken token)
            {
                var tool = Path.GetFileNameWithoutExtension(exe);
                calls.Add((tool, arguments.ToArray()));
                switch (tool)
                {
                    case "pto_gen":
                        File.WriteAllText(Path.Combine(folder, "project.pto"), "p f0 w100 h100 v50\ni w10 h10 n\"0000.jpg\"\ni w10 h10 n\"0001.jpg\"\nc n0 N1 x1 y1 X2 Y2 t0\n");
                        break;
                    case "nona":
                        File.WriteAllText(Path.Combine(folder, "remapped0000.tif"), "");
                        File.WriteAllText(Path.Combine(folder, "remapped0001.tif"), "");
                        break;
                    case "enblend":
                        File.WriteAllText(Path.Combine(folder, "panorama.tif"), "stitched");
                        break;
                }

                return new BoundedProcessResult(BoundedProcessStatus.Completed, 0, "", "");
            }

            var output = HuginRuntime.OutputPathFor(photos[0], "panorama");
            var steps = new List<HuginProgress>();
            var result = HuginRuntime.StitchPanorama(bin, photos, output, new SynchronousProgress(steps.Add), TestContext.Current.CancellationToken, Fake);

            Assert.Equal(HuginRunStatus.Done, result.Status);
            Assert.Equal(Path.Combine(temp.Path, "left, one panorama.tif"), result.OutputPath);
            Assert.Equal("stitched", File.ReadAllText(output));
            Assert.Equal(["pto_gen", "cpfind", "cpclean", "autooptimiser", "pano_modify", "nona", "enblend"], calls.Select(call => call.Tool));
            // The photos go in under plain numbered names, each value its own argument.
            Assert.Equal(["-o", "project.pto", "0000.jpg", "0001.jpg"], calls[0].Arguments);
            Assert.Equal(["--compression=LZW", "-o", "panorama.tif", "remapped0000.tif", "remapped0001.tif"], calls[^1].Arguments);
            Assert.Equal(Enumerable.Range(1, 8), steps.Select(step => step.Number));
            Assert.Empty(Directory.EnumerateFileSystemEntries(HuginRuntime.RunDirectory));
            // A second run never writes over the first.
            Assert.Equal(Path.Combine(temp.Path, "left, one panorama (2).tif"), HuginRuntime.OutputPathFor(photos[0], "panorama"));

            // With no control points left after cleaning, nothing is stitched or saved.
            calls.Clear();
            var none = HuginRuntime.StitchPanorama(bin, photos, Path.Combine(temp.Path, "none.tif"), null, TestContext.Current.CancellationToken,
                (exe, arguments, folder, limit, token) =>
                {
                    calls.Add((Path.GetFileNameWithoutExtension(exe), arguments.ToArray()));
                    if (exe.EndsWith("pto_gen.exe", StringComparison.Ordinal))
                        File.WriteAllText(Path.Combine(folder, "project.pto"), "p f0 w100 h100 v50\n");
                    return new BoundedProcessResult(BoundedProcessStatus.Completed, 0, "", "");
                });
            Assert.Equal(HuginRunStatus.NoOverlap, none.Status);
            Assert.Equal(["pto_gen", "cpfind", "cpclean"], calls.Select(call => call.Tool));
            Assert.False(File.Exists(Path.Combine(temp.Path, "none.tif")));

            Assert.Equal(HuginRunStatus.NotFound, HuginRuntime.StitchPanorama(temp.Path, photos, output, null, TestContext.Current.CancellationToken, Fake).Status);
        }
        finally
        {
            HuginRuntime.RunDirectory = null;
        }
    }

    [Fact]
    public void BringPhotos_TurnsFormatsHuginCantReadIntoSixteenBitTiffs()
    {
        using var temp = TestDirectory.Create();
        var webp = Path.Combine(temp.Path, "shot.webp");
        using (var image = ExportEncoderServiceTests.SolidImage(40, 30))
            image.Write(webp, MagickFormat.WebP);
        var run = Directory.CreateDirectory(Path.Combine(temp.Path, "run")).FullName;

        var names = HuginRuntime.BringPhotos([WriteJpeg(temp.Path, "a.jpg"), webp], run, TestContext.Current.CancellationToken);

        Assert.Equal(["0000.jpg", "0001.tif"], names);
        using var tiff = new MagickImage(Path.Combine(run, "0001.tif"));
        Assert.Equal((MagickFormat.Tiff, 16u, 40u), (tiff.Format, tiff.Depth, tiff.Width));
    }

    [Fact]
    public void StitchPanorama_JoinsThreeOverlappingPhotos_WithTheRealHugin()
    {
        var bin = Environment.GetEnvironmentVariable("IMAGES_TEST_HUGIN");
        if (!HuginRuntime.HasTools(bin, HuginRuntime.PanoramaTools))
            Assert.Skip("Set IMAGES_TEST_HUGIN to Hugin's bin folder to stitch for real.");

        using var temp = TestDirectory.Create();
        HuginRuntime.RunDirectory = Directory.CreateDirectory(Path.Combine(temp.Path, "runs")).FullName;
        try
        {
            // Blurred noise has corners everywhere for cpfind; each tile shares 300 pixels with the next.
            var photos = new List<string>();
            var noise = new byte[1800 * 600 * 3];
            new Random(7).NextBytes(noise);
            using (var scene = new MagickImage(noise, new PixelReadSettings(1800, 600, StorageType.Char, PixelMapping.RGB)))
            {
                scene.Blur(0, 4);
                scene.Normalize();
                foreach (var x in new[] { 0, 500, 1000 })
                {
                    using var tile = (MagickImage)scene.Clone();
                    tile.Crop(new MagickGeometry(x, 0, 800, 600));
                    tile.ResetPage();
                    var path = Path.Combine(temp.Path, $"tile{x}.jpg");
                    tile.Quality = 92;
                    tile.Write(path, MagickFormat.Jpeg);
                    photos.Add(path);
                }
            }

            var output = Path.Combine(temp.Path, "panorama.tif");
            var result = HuginRuntime.StitchPanorama(bin, photos, output, null, TestContext.Current.CancellationToken);

            Assert.True(result.Status == HuginRunStatus.Done, result.Status + " " + result.Message);
            using var panorama = new MagickImage(output);
            Assert.InRange(panorama.Width, 1500u, 2600u);
            Assert.InRange(panorama.Height, 450u, 800u);
            Assert.Empty(Directory.EnumerateFileSystemEntries(HuginRuntime.RunDirectory));

            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => HuginRuntime.StitchPanorama(bin, photos, Path.Combine(temp.Path, "canceled.tif"), null, canceled.Token));
            Assert.False(File.Exists(Path.Combine(temp.Path, "canceled.tif")));
        }
        finally
        {
            HuginRuntime.RunDirectory = null;
        }
    }

    internal static string FakeBin(string root)
    {
        var bin = Directory.CreateDirectory(Path.Combine(root, "bin")).FullName;
        foreach (var tool in HuginRuntime.PanoramaTools)
            File.WriteAllText(Path.Combine(bin, tool + ".exe"), "");
        return bin;
    }

    private static string WriteJpeg(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        using var image = ExportEncoderServiceTests.SolidImage(16, 12);
        image.Write(path, MagickFormat.Jpeg);
        return path;
    }

    private sealed class SynchronousProgress(Action<HuginProgress> report) : IProgress<HuginProgress>
    {
        public void Report(HuginProgress value) => report(value);
    }
}
