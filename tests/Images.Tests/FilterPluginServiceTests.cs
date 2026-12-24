using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

// V70-03: runs the real Images.FilterHost.exe (built beside this project by its reference) on
// Fixtures/filters/ImagesInvertTest.8bf, a 64-bit filter built from Fixtures/filters/source that
// inverts the color planes and shows no dialog.
public sealed class FilterPluginServiceTests
{
    [Fact]
    public void ListsTheSixtyFourBitFilterAndMarksTheRestAsNotSupported()
    {
        using var temp = TestDirectory.Create();
        File.Copy(TestFilter(), Path.Combine(temp.Path, "ImagesInvertTest.8bf"));
        // Any 32-bit Windows DLL has the PE header of a 32-bit filter.
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "version.dll"), Path.Combine(temp.Path, "Old32.8bf"));
        File.WriteAllText(Path.Combine(temp.Path, "Notes.8bf"), "not a filter");

        var filters = FilterPluginService.List(temp.Path, HostPath());

        var invert = Assert.Single(filters, filter => filter.Supported);
        Assert.Equal(("Invert (Images test)", "Images test", "PluginMain"), (invert.Title, invert.Category, invert.EntryPoint));
        Assert.Equal(Localization.Strings.FilterPluginsThirtyTwoBit, Assert.Single(filters, filter => filter.Title == "Old32").Reason);
        Assert.Equal(Localization.Strings.FilterPluginsNotAFilter, Assert.Single(filters, filter => filter.Title == "Notes").Reason);
    }

    [Fact]
    public void AppliesTheFilterToATwelveMegapixelPictureInTheChildProcess()
    {
        using var temp = TestDirectory.Create();
        var input = Path.Combine(temp.Path, "input.png");
        var output = Path.Combine(temp.Path, "output.png");
        using (var picture = new MagickImage(new MagickColor("#2050a0"), 4000, 3000))
        {
            picture.AddNoise(NoiseType.Random);
            picture.Depth = 8;
            picture.Write(input, MagickFormat.Png);
        }
        var filter = Assert.Single(FilterPluginService.List(Path.GetDirectoryName(TestFilter())!, HostPath()), candidate => candidate.Supported);

        var result = FilterPluginService.Run(filter, input, output, IntPtr.Zero, HostPath(), TestContext.Current.CancellationToken);

        Assert.True(result.Status == FilterRunStatus.Applied, $"{result.Status}: {result.Message}");
        using var before = new MagickImage(input);
        using var after = new MagickImage(output);
        Assert.Equal((4000u, 3000u), (after.Width, after.Height));
        using var beforePixels = before.GetPixels();
        using var afterPixels = after.GetPixels();
        foreach (var (x, y) in new[] { (0, 0), (1999, 1500), (3999, 2999) })
        {
            var original = beforePixels.GetPixel(x, y).ToColor()!;
            var inverted = afterPixels.GetPixel(x, y).ToColor()!;
            Assert.Equal(Quantum.Max - original.R, inverted.R, 1f);
            Assert.Equal(Quantum.Max - original.G, inverted.G, 1f);
            Assert.Equal(Quantum.Max - original.B, inverted.B, 1f);
        }
    }

    private static string TestFilter() => Path.Combine(RepositoryRoot(), "tests", "Images.Tests", "Fixtures", "filters", "ImagesInvertTest.8bf");

    private static string HostPath()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Release";
        var path = Path.Combine(RepositoryRoot(), "src", "Images.FilterHost", "bin", configuration, "net48", FilterPluginService.HostFileName);
        return File.Exists(path) ? path : throw new FileNotFoundException("The filter host was not built.", path);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Images.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate the Images repository root.");
    }
}
