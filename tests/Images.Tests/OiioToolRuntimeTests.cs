using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class OiioToolRuntimeTests
{
    private static string StagedDirectory => Path.Combine(InstallerScript.RepositoryRoot(), "src", "Images", "Codecs", "OpenImageIO");

    // With the tools staged and the setting on, a DPX, a two-part EXR and a deep EXR open through
    // oiiotool (the two-part EXR as two pages, the deep one flattened), and idiff tells a copy from a
    // changed file with its largest error. The pinned 3.2.4.0 wheel carries OpenEXR 3.5.5, so the
    // EXR floor isn't lowered (V140-386).
    [Fact]
    public void StagedTools_OpenDpxAndMultiPartAndDeepExr_AndMeasureDifferences()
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
        var deep = Path.Combine(temp.Path, "deep.exr");
        Oiiotool("--pattern", "constant:color=1,0.5,0.25,1", "64x48", "4", "--deepen", "-d", "half", "-o", deep);

        // Magick.NET alone shows one part of the two and can't read the deep file at all.
        Assert.Equal(1, ImageLoader.Load(exr).Pages?.PageCount ?? 1);
        Assert.Throws<InvalidOperationException>(() => ImageLoader.Load(deep));

        var previousCache = OiioToolRuntime.CacheDirectory;
        OiioToolRuntime.DirectoryOverride = StagedDirectory;
        OiioToolRuntime.CacheDirectory = Path.Combine(temp.Path, "oiio");
        OiioToolRuntime.Enabled = true;
        try
        {
            Assert.False(OiioToolRuntime.HoldsExrBack);
            Assert.True(OiioToolRuntime.Handles(exr));
            Assert.True(OiioToolRuntime.Handles(deep));

            var flattened = ImageLoader.Load(deep);
            Assert.StartsWith("OpenImageIO", flattened.DecoderUsed);
            Assert.Equal((64, 48), (flattened.PixelWidth, flattened.PixelHeight));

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

    // Multi-part and deep EXR go to the tools only once their OpenEXR is 3.5.5 or newer, read from
    // the names the wheel gives its DLLs. A bundle that doesn't say is treated as too old.
    [Theory]
    [InlineData("OpenEXR_v_3_5_2_OpenImageIO_v3_2.dll", "3.5.2", true)]
    [InlineData("OpenEXRCore_v_3_5_4_OpenImageIO_v3_2.dll", "3.5.4", true)]
    [InlineData("OpenEXR_v_3_5_5_OpenImageIO_v3_2.dll", "3.5.5", false)]
    [InlineData("OpenEXR_v_3_6_0_OpenImageIO_v3_3.dll", "3.6.0", false)]
    [InlineData("OpenEXR-3_5.dll", null, true)]
    public void ExrIsHeldBack_UntilTheStagedOpenExrHasTheFixes(string dllName, string? version, bool held)
    {
        using var temp = TestDirectory.Create();
        File.WriteAllBytes(Path.Combine(temp.Path, dllName), []);
        OiioToolRuntime.DirectoryOverride = temp.Path;
        try
        {
            Assert.Equal(version is null ? null : Version.Parse(version), OiioToolRuntime.OpenExrVersion);
            Assert.Equal(held, OiioToolRuntime.HoldsExrBack);
            Assert.Equal(held, OiioToolRuntime.ExrHoldNote is not null);
        }
        finally
        {
            OiioToolRuntime.DirectoryOverride = null;
        }
    }

    // The tools run in the offline container: a picture is read from a copy in the run folder and
    // nothing is written or read beside it. While their OpenEXR is too old a two-part EXR opens
    // the usual way with a line saying why, DPX still converts, and a JPEG XL named .dpx is refused.
    [Fact]
    public void StagedTools_RunOffline_HoldExrBack_AndRefuseARenamedFile()
    {
        if (!File.Exists(Path.Combine(StagedDirectory, "oiiotool.exe")))
            Assert.Skip("Stage the OpenImageIO tools with scripts/Prepare-OiioBundle.ps1 to run this.");

        using var temp = TestDirectory.Create();
        var dpx = Path.Combine(temp.Path, "plate.dpx");
        var exr = Path.Combine(temp.Path, "render.exr");
        var renamed = Path.Combine(temp.Path, "renamed.dpx");
        Oiiotool("--pattern", "fill:top=0.1,0.2,0.3:bottom=0.8,0.7,0.6", "64x48", "3", "-d", "uint10", "-o", dpx);
        Oiiotool("--pattern", "constant:color=1,0.5,0.25", "64x48", "3", "--attrib", "oiio:subimagename", "beauty",
            "--pattern", "constant:color=0.5", "64x48", "1", "--chnames", "Z", "--attrib", "oiio:subimagename", "depth",
            "--siappend", "-d", "half", "-o", exr);
        var photo = Path.Combine(temp.Path, "photo.jxl");
        Oiiotool("--pattern", "constant:color=1,0,0", "64x48", "3", "-o", photo);
        File.Move(photo, renamed);

        var previousCache = OiioToolRuntime.CacheDirectory;
        var previousFloor = OiioToolRuntime.MinimumOpenExr;
        OiioToolRuntime.DirectoryOverride = StagedDirectory;
        OiioToolRuntime.CacheDirectory = Path.Combine(temp.Path, "oiio");
        OiioToolRuntime.MinimumOpenExr = new Version(99, 0, 0);
        OiioToolRuntime.Enabled = true;
        try
        {
            Assert.False(OiioToolRuntime.Handles(exr));
            var render = ImageLoader.Load(exr);
            Assert.DoesNotContain("OpenImageIO (oiiotool)", render.DecoderUsed);
            Assert.Equal(1, render.Pages?.PageCount ?? 1);
            Assert.Contains("99.0.0", render.DecoderUsed);
            Assert.EndsWith(OiioToolRuntime.ExrHoldNote!, render.DecoderUsed);

            // DPX still converts, its run folder is gone afterwards, and the copy that is kept
            // no longer lets the container change it.
            var converted = OiioToolRuntime.ConvertForViewing(dpx);
            Assert.Empty(Directory.GetDirectories(OiioToolRuntime.CacheDirectory));
            Assert.DoesNotContain(
                new FileInfo(converted).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(),
                rule => rule.IdentityReference.Equals(OfflineSandbox.OpenImageIO.ContainerSid));

            Assert.Throws<InvalidOperationException>(() => OiioToolRuntime.ConvertForViewing(renamed));

            // Straight at the tool: it writes in its run folder, and can neither write nor read beside it.
            var tool = OiioToolRuntime.OiioTool!;
            var run = Directory.CreateDirectory(Path.Combine(temp.Path, "run")).FullName;
            OfflineSandbox.OpenImageIO.Allow(run, FileSystemRights.Modify);
            var inside = Path.Combine(run, "plate.dpx");
            File.Copy(dpx, inside);
            var limit = TimeSpan.FromSeconds(30);
            Assert.Equal(0, OiioToolRuntime.Run(OiioToolRuntime.BuildConversion(tool, inside, Path.Combine(run, "inside.tif"), 0), run, limit, 65536).ExitCode);

            var outside = Path.Combine(temp.Path, "outside.tif");
            Assert.NotEqual(0, OiioToolRuntime.Run(OiioToolRuntime.BuildConversion(tool, inside, outside, 0), run, limit, 65536).ExitCode);
            Assert.False(File.Exists(outside));

            var fromOutside = Path.Combine(run, "from-outside.tif");
            Assert.NotEqual(0, OiioToolRuntime.Run(OiioToolRuntime.BuildConversion(tool, dpx, fromOutside, 0), run, limit, 65536).ExitCode);
            Assert.False(File.Exists(fromOutside));
        }
        finally
        {
            OiioToolRuntime.Enabled = false;
            OiioToolRuntime.DirectoryOverride = null;
            OiioToolRuntime.CacheDirectory = previousCache;
            OiioToolRuntime.MinimumOpenExr = previousFloor;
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
