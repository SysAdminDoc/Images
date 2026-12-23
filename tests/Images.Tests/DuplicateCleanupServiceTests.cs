using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class DuplicateCleanupServiceTests
{
    [Fact]
    public void Scan_GroupsExactHashDuplicates()
    {
        using var temp = TestDirectory.Create();
        var first = Path.Combine(temp.Path, "first.png");
        var second = Path.Combine(temp.Path, "second.png");
        WriteImage(first, MagickColors.Red);
        File.Copy(first, second);
        WriteImage(Path.Combine(temp.Path, "different.png"), MagickColors.Blue);

        var result = new DuplicateCleanupService().Scan([temp.Path], similarityThreshold: 4);

        var exact = Assert.Single(result.Findings, finding => finding.Kind == DuplicateCleanupFindingKind.ExactDuplicate);
        Assert.Equal(2, exact.CandidateCount);
        Assert.Contains(exact.Candidates, candidate => candidate.FileName == "first.png");
        Assert.Contains(exact.Candidates, candidate => candidate.FileName == "second.png");
        Assert.Equal(3, result.FileCount);
        Assert.Equal(1, result.ExactGroupCount);
    }

    [Fact]
    public void Scan_FindsPerceptuallySimilarImagesWhenHashesDiffer()
    {
        using var temp = TestDirectory.Create();
        WritePatternedImage(Path.Combine(temp.Path, "pattern-a.png"), variant: false);
        WritePatternedImage(Path.Combine(temp.Path, "pattern-b.png"), variant: true);

        var result = new DuplicateCleanupService().Scan([temp.Path], similarityThreshold: 6);

        var similar = Assert.Single(result.Findings, finding => finding.Kind == DuplicateCleanupFindingKind.SimilarImage);
        Assert.Equal(2, similar.CandidateCount);
        Assert.True(similar.Distance <= 6);
        Assert.Contains("pattern", similar.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Scan_ComparesDocumentsByContentWithoutCountingThemAsFailures()
    {
        using var temp = TestDirectory.Create();
        temp.WriteFile("a.pdf", "%PDF-1.4 ");
        temp.WriteFile("b.jpg", "%PDF-1.4 ");
        temp.WriteFile("c.jpg", "damaged");

        var result = new DuplicateCleanupService().Scan([temp.Path], similarityThreshold: 6);

        Assert.Equal(1, result.ExactGroupCount);
        Assert.Equal(1, result.FailedCount);
    }

    [Fact]
    public void Scan_SortsReferenceFolderCandidateAsPreferredKeep()
    {
        using var temp = TestDirectory.Create();
        var scan = Directory.CreateDirectory(Path.Combine(temp.Path, "scan"));
        var reference = Directory.CreateDirectory(Path.Combine(temp.Path, "reference"));
        var scanCopy = Path.Combine(scan.FullName, "copy.png");
        var referenceCopy = Path.Combine(reference.FullName, "original.png");
        WriteImage(referenceCopy, MagickColors.Green);
        File.Copy(referenceCopy, scanCopy);

        var result = new DuplicateCleanupService().Scan([temp.Path], [reference.FullName], similarityThreshold: 4);

        var exact = Assert.Single(result.Findings, finding => finding.Kind == DuplicateCleanupFindingKind.ExactDuplicate);
        Assert.True(exact.Candidates[0].IsReference);
        Assert.Equal(referenceCopy, exact.Candidates[0].Path);
        Assert.Equal(scanCopy, exact.ExtraCandidates[0].Path);
    }

    [Fact]
    public void Scan_SkipsReparsePointDirectories()
    {
        using var temp = TestDirectory.Create();
        var scan = Directory.CreateDirectory(Path.Combine(temp.Path, "scan")).FullName;
        var linkedTarget = Directory.CreateDirectory(Path.Combine(temp.Path, "linked-target")).FullName;
        WriteImage(Path.Combine(scan, "real.png"), MagickColors.Green);
        WriteImage(Path.Combine(linkedTarget, "linked.png"), MagickColors.Green);
        ReparsePointTestHelper.CreateDirectoryLinkOrSkip(Path.Combine(scan, "linked"), linkedTarget);

        var result = new DuplicateCleanupService().Scan([scan], similarityThreshold: 4);

        Assert.Equal(1, result.FileCount);
        Assert.Empty(result.Findings);
    }

    [Fact]
    public void Quarantine_MovesFilesIntoUniqueBatchAndWritesManifest()
    {
        using var temp = TestDirectory.Create();
        var quarantineRoot = Path.Combine(temp.Path, "quarantine-root");
        var first = Path.Combine(temp.Path, "first.png");
        var second = Path.Combine(temp.Path, "second.png");
        WriteImage(first, MagickColors.Yellow);
        WriteImage(second, MagickColors.Blue);
        var service = new DuplicateCleanupService(() => quarantineRoot);

        var result = service.Quarantine([first, second]);

        Assert.True(result.IsAvailable);
        Assert.NotNull(result.BatchDirectory);
        Assert.Equal(2, result.MovedCount);
        Assert.Equal(0, result.FailedCount);
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
        Assert.All(result.Moved, moved => Assert.True(File.Exists(moved.DestinationPath)));
        Assert.True(File.Exists(Path.Combine(result.BatchDirectory!, "manifest.tsv")));
    }

    [Fact]
    public void Quarantine_MovesMatchingSidecars()
    {
        using var temp = TestDirectory.Create();
        var quarantineRoot = Path.Combine(temp.Path, "quarantine-root");
        var image = Path.Combine(temp.Path, "duplicate.png");
        WriteImage(image, MagickColors.Yellow);
        File.WriteAllText(image + ".xmp", "full-name sidecar");
        File.WriteAllText(Path.Combine(temp.Path, "duplicate.xmp"), "stem sidecar");
        var service = new DuplicateCleanupService(() => quarantineRoot);

        var result = service.Quarantine([image]);

        var moved = Assert.Single(result.Moved);
        Assert.Equal(2, moved.Sidecars.Count);
        Assert.Equal("full-name sidecar", File.ReadAllText(moved.DestinationPath + ".xmp"));
        Assert.Equal("stem sidecar", File.ReadAllText(Path.Combine(Path.GetDirectoryName(moved.DestinationPath)!, "duplicate.xmp")));
    }

    [Theory]
    [InlineData("DSC1.jpg", "DSC1.nef", false)]
    [InlineData("DSC1.nef", "DSC1.jpg", true)]
    [InlineData("DSC1.nef", "DSC1.dng", false)]
    [InlineData("DSC1.jpg", "DSC1.png", false)]
    [InlineData("DSC1.jpg", "DSC1.txt", true)]
    [InlineData("DSC1.jpg", "DSC1.edit.nef", true)]
    public void Sidecar_StaysWithTheOtherPhotoItMayBelongTo(string moving, string staying, bool sidecarMoves)
    {
        using var temp = TestDirectory.Create();
        temp.WriteFile(staying, "stays");
        temp.WriteFile("DSC1.xmp", "edits");
        temp.WriteFile(moving + ".xmp", "tags");
        var target = Path.Combine(temp.Path, "moved");

        var moved = SidecarCompanionFiles.TryMoveAlongside(Path.Combine(temp.Path, moving), Path.Combine(target, moving));

        Assert.Equal(sidecarMoves, File.Exists(Path.Combine(target, "DSC1.xmp")));
        Assert.Equal(!sidecarMoves, File.Exists(Path.Combine(temp.Path, "DSC1.xmp")));
        Assert.True(File.Exists(Path.Combine(target, moving + ".xmp")));
        Assert.Equal(sidecarMoves ? 2 : 1, moved.Count);
    }

    [Fact]
    public void HammingDistance_CountsChangedBits()
    {
        Assert.Equal(4, DuplicateCleanupService.HammingDistance(0b1111UL, 0b0000UL));
    }

    private static void WriteImage(string path, IMagickColor<float> color)
    {
        using var image = new MagickImage(color, 16, 16)
        {
            Format = MagickFormat.Png
        };
        image.Write(path);
    }

    private static void WritePatternedImage(string path, bool variant)
    {
        const int width = 16;
        const int height = 16;
        const int stride = width * 4;
        var pixels = new byte[stride * height];

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var offset = (y * stride) + (x * 4);
                var value = (byte)((x * 9) + (y * 5));
                if (variant && x is >= 6 and <= 9 && y is >= 6 and <= 9)
                    value = (byte)Math.Min(255, value + 18);

                pixels[offset] = (byte)Math.Max(0, value - 8);
                pixels[offset + 1] = value;
                pixels[offset + 2] = (byte)Math.Min(255, value + 10);
                pixels[offset + 3] = 0xFF;
            }
        }

        var bitmap = BitmapSource.Create(
            width,
            height,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            pixels,
            stride);
        bitmap.Freeze();

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
