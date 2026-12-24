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

    [Theory]
    [InlineData(null, "big.jpg")]
    [InlineData("Folder=reference;Resolution=largest", "sharp.png")]
    [InlineData("Folder=reference;FileSize=smallest", "small.tif")]
    [InlineData("CaptureDate=oldest;FileSize=largest", "small.tif")]
    [InlineData("CaptureDate=newest;FileSize=largest", "sharp.png")]
    [InlineData("Format=TIFF;FileSize=largest", "small.tif")]
    [InlineData("-Resolution=largest;-FileSize=largest", "big.jpg")]
    public void KeepRules_InOrder_PickTheFileToKeep(string? rules, string expected)
    {
        DuplicateCleanupCandidate[] files =
        [
            Candidate("small.tif", size: 100, pixels: 100, captured: new DateTime(2020, 1, 1)),
            Candidate("sharp.png", size: 200, pixels: 900, captured: new DateTime(2024, 1, 1)),
            Candidate("big.jpg", size: 300, pixels: 400, captured: null),
        ];

        Assert.Equal(expected, DuplicateKeepRules.Sort(files, DuplicateKeepRules.Parse(rules))[0].FileName);
    }

    [Fact]
    public void KeepRules_DefaultOrder_PutsReferenceThenSizeThenName()
    {
        DuplicateCleanupCandidate[] files =
        [
            Candidate("b.jpg", size: 100),
            Candidate("a.jpg", size: 100),
            Candidate("large.jpg", size: 500),
            Candidate("reference.jpg", size: 1) with { IsReference = true },
        ];

        var sorted = DuplicateKeepRules.Sort(files, DuplicateKeepRules.Parse(null));

        Assert.Equal(["reference.jpg", "large.jpg", "a.jpg", "b.jpg"], sorted.Select(file => file.FileName));
        Assert.Equal(DuplicateKeepRuleKind.FileSize, DuplicateKeepRules.FindDecidingRule(sorted[1], sorted[2], DuplicateKeepRules.Default));
        Assert.Null(DuplicateKeepRules.FindDecidingRule(sorted[2], sorted[3], DuplicateKeepRules.Default));
    }

    [Fact]
    public void KeepRules_ArePersistedInOrderAndSurviveUnknownParts()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "settings.db");
        DuplicateKeepRule[] rules =
        [
            new(DuplicateKeepRuleKind.Format, "PNG", IsEnabled: true),
            new(DuplicateKeepRuleKind.Resolution, DuplicateKeepRules.Smallest, IsEnabled: false),
            new(DuplicateKeepRuleKind.CaptureDate, DuplicateKeepRules.Newest, IsEnabled: true),
            new(DuplicateKeepRuleKind.FileSize, DuplicateKeepRules.Largest, IsEnabled: true),
            new(DuplicateKeepRuleKind.Folder, DuplicateKeepRules.Reference, IsEnabled: false),
        ];

        DuplicateKeepRules.Save(new SettingsService(path), rules);

        Assert.Equal(rules, DuplicateKeepRules.Load(new SettingsService(path)));
        var damaged = DuplicateKeepRules.Parse("Mood=best;Format=GIF99;Format=PNG;;-;Resolution");
        Assert.Equal(new DuplicateKeepRule(DuplicateKeepRuleKind.Format, "RAW", IsEnabled: true), damaged[0]);
        Assert.Equal(5, damaged.Count);
        Assert.All(damaged.Skip(1), rule => Assert.False(rule.IsEnabled));
    }

    [Fact]
    public void Plan_CountsWhatEachRuleWouldRemoveAndMovesNothing()
    {
        using var temp = TestDirectory.Create();
        var reference = Directory.CreateDirectory(Path.Combine(temp.Path, "reference")).FullName;
        WriteImage(Path.Combine(reference, "red.png"), MagickColors.Red);
        File.Copy(Path.Combine(reference, "red.png"), Path.Combine(temp.Path, "red copy.png"));
        WriteImage(Path.Combine(temp.Path, "blue.png"), MagickColors.Blue);
        File.Copy(Path.Combine(temp.Path, "blue.png"), Path.Combine(temp.Path, "blue copy.png"));
        File.Copy(Path.Combine(temp.Path, "blue.png"), Path.Combine(temp.Path, "blue copy 2.png"));
        WriteGradient(Path.Combine(temp.Path, "wide.png"), 64);
        WriteGradient(Path.Combine(temp.Path, "tiny.png"), 32);
        var rules = DuplicateKeepRules.Parse("Folder=reference;Resolution=largest");
        var before = Directory.GetFiles(temp.Path, "*", SearchOption.AllDirectories);

        var findings = new DuplicateCleanupService()
            .Scan([temp.Path], [reference], similarityThreshold: 2, keepRules: rules)
            .Findings
            .Where(finding => finding.Kind == DuplicateCleanupFindingKind.ExactDuplicate ||
                finding.Candidates.All(candidate => candidate.FileName is "wide.png" or "tiny.png"))
            .ToArray();
        var exactOnly = DuplicateCleanupService.BuildPlan(findings, rules, includeSimilar: false);
        var plan = DuplicateCleanupService.BuildPlan(findings, rules, includeSimilar: true);

        Assert.Equal(3, exactOnly.Removals.Count);
        Assert.Equal(4, plan.Removals.Count);
        Assert.Equal(1, plan.CountDecidedBy(DuplicateKeepRuleKind.Folder));
        Assert.Equal(1, plan.CountDecidedBy(DuplicateKeepRuleKind.Resolution));
        Assert.Equal(0, plan.CountDecidedBy(DuplicateKeepRuleKind.FileSize));
        Assert.Equal(2, plan.CountDecidedBy(null));
        Assert.Contains(plan.Removals, removal => removal.Remove.FileName == "tiny.png" && removal.Keep.FileName == "wide.png");
        Assert.Equal(before, Directory.GetFiles(temp.Path, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("exif", "Copyright")]
    [InlineData("xmp", "CountryCode")]
    [InlineData("iptc", "IPTC Caption")]
    [InlineData("icc", "Adobe")]
    [InlineData("sidecar", "Label")]
    [InlineData("damaged sidecar", "couldn't be read")]
    public void Plan_FileHoldingSomethingTheKeptFileLacks_IsNeverSelected(string kind, string mentioned)
    {
        using var temp = TestDirectory.Create();
        WriteGradient(Path.Combine(temp.Path, "wide.jpg"), 64);
        var extra = Path.Combine(temp.Path, "tiny.jpg");
        WriteGradient(extra, 32, image =>
        {
            if (kind == "exif")
            {
                var exif = new ExifProfile();
                exif.SetValue(ExifTag.Copyright, "Someone");
                exif.SetValue(ExifTag.Software, "Every copy has its own");
                image.SetProfile(exif);
            }
            else if (kind == "iptc")
            {
                var iptc = new IptcProfile();
                iptc.SetValue(IptcTag.Caption, "A walk");
                image.SetProfile(iptc);
            }
            else if (kind == "xmp")
            {
                image.SetProfile(new XmpProfile(System.Text.Encoding.UTF8.GetBytes(
                    Xmp("Iptc4xmpCore:CountryCode=\"NZ\" xmlns:Iptc4xmpCore=\"http://iptc.org/std/Iptc4xmpCore/1.0/xmlns/\" xmp:ModifyDate=\"2026-01-01\""))));
            }
            else if (kind == "icc")
            {
                image.SetProfile(ColorProfiles.AdobeRGB1998);
            }
        });
        if (kind == "sidecar")
            File.WriteAllText(extra + ".xmp", Xmp("xmp:Label=\"Red\""));
        else if (kind == "damaged sidecar")
            File.WriteAllText(extra + ".xmp", "<x:xmpmeta");
        var rules = DuplicateKeepRules.Parse("Resolution=largest");
        var quarantineRoot = Path.Combine(temp.Path, "quarantine");
        var service = new DuplicateCleanupService(() => quarantineRoot);

        var findings = service.Scan([temp.Path], similarityThreshold: 6, keepRules: rules).Findings;
        var plan = DuplicateCleanupService.BuildPlan(findings, rules, includeSimilar: true);

        var finding = Assert.Single(findings);
        Assert.Equal("wide.jpg", finding.PrimaryCandidate!.FileName);
        Assert.Empty(plan.Removals);
        var held = Assert.Single(plan.HeldBack);
        Assert.Equal(extra, held.File.Path);
        Assert.Contains(mentioned, held.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("Software", held.Reason, StringComparison.Ordinal);

        // Only an explicit choice removes it.
        var removal = new DuplicateCleanupRemoval(finding.PrimaryCandidate, finding.SecondaryCandidate!, null);
        Assert.Equal(0, service.Quarantine([removal]).MovedCount);
        Assert.Equal(1, service.Quarantine([removal with { LossAccepted = true }]).MovedCount);
    }

    [Fact]
    public void Plan_NeverRemovesAFileAnotherGroupKeeps()
    {
        var a = Candidate("a.jpg", size: 300, sha: "a");
        var b = Candidate("b.jpg", size: 200, sha: "b");
        var c = Candidate("c.jpg", size: 100, sha: "c");
        DuplicateCleanupFinding[] findings =
        [
            new(DuplicateCleanupFindingKind.SimilarImage, [b, c], Distance: 1, MaxDistance: 6),
            new(DuplicateCleanupFindingKind.SimilarImage, [a, b], Distance: 4, MaxDistance: 6),
        ];

        var plan = DuplicateCleanupService.BuildPlan(findings, DuplicateKeepRules.Default, includeSimilar: true);

        Assert.Equal("c.jpg", Assert.Single(plan.Removals).Remove.FileName);
        Assert.Equal("b.jpg", Assert.Single(plan.HeldBack).File.FileName);
    }

    [Fact]
    public void Quarantine_KeptFileInheritsHighestRatingAndEveryKeyword_AndOneUndoPutsItAllBack()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var keep = Path.Combine(photos, "a.png");
        WriteImage(keep, MagickColors.Teal);
        File.Copy(keep, Path.Combine(photos, "b.png"));
        File.Copy(keep, Path.Combine(photos, "c.png"));
        var keepSidecar = Xmp("xmp:Rating=\"2\"", "<dc:subject><rdf:Bag><rdf:li>Beach</rdf:li></rdf:Bag></dc:subject>");
        File.WriteAllText(keep + ".xmp", keepSidecar);
        File.WriteAllText(
            Path.Combine(photos, "b.png.xmp"),
            Xmp("xmp:Rating=\"5\"", "<dc:subject><rdf:Bag><rdf:li>beach</rdf:li><rdf:li>New York, 2024</rdf:li></rdf:Bag></dc:subject>"));
        File.WriteAllText(
            Path.Combine(photos, "c.png.xmp"),
            Xmp("xmp:Rating=\"3\"", "<lr:hierarchicalSubject><rdf:Bag><rdf:li>Places|Paris</rdf:li></rdf:Bag></lr:hierarchicalSubject>"));
        var before = Snapshot(photos);
        var service = new DuplicateCleanupService(() => Path.Combine(temp.Path, "quarantine"));
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var findings = service.Scan([photos]).Findings;

        var result = service.Quarantine(DuplicateCleanupService.BuildPlan(findings, DuplicateKeepRules.Default, includeSimilar: false).Removals);
        var batchId = DuplicateCleanupService.Record(result, recovery);

        Assert.Equal(2, result.MovedCount);
        Assert.Equal(["a.png", "a.png.xmp"], Directory.GetFiles(photos).Select(Path.GetFileName).Order());
        var kept = new XmpSidecarImportService().ImportForImage(keep);
        Assert.Equal(5, kept.Rating);
        Assert.Equal(["Beach", "New York, 2024"], kept.FlatKeywords);
        Assert.Equal(["Places|Paris"], kept.HierarchicalKeywords);

        var undone = recovery.RestoreBatch(batchId);

        Assert.Equal(2, undone.RestoredCount);
        Assert.Equal(0, undone.FailedCount);
        Assert.Equal(before, Snapshot(photos));
        Assert.Empty(recovery.ListRestorableBatch(batchId));
    }

    [Fact]
    public void Quarantine_KeptFileWithoutASidecar_GetsOneThatTheUndoRemoves()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        WriteGradient(Path.Combine(photos, "wide.jpg"), 64, image => image.SetProfile(new XmpProfile(System.Text.Encoding.UTF8.GetBytes(
            Xmp("xmp:Rating=\"4\"", "<dc:subject><rdf:Bag><rdf:li>own</rdf:li></rdf:Bag></dc:subject>")))));
        WriteGradient(Path.Combine(photos, "tiny.jpg"), 32, image =>
        {
            var iptc = new IptcProfile();
            iptc.SetValue(IptcTag.Keyword, "inherited");
            image.SetProfile(iptc);
        });
        var before = Snapshot(photos);
        var service = new DuplicateCleanupService(() => Path.Combine(temp.Path, "quarantine"));
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var findings = service.Scan([photos]).Findings;

        var result = service.Quarantine(DuplicateCleanupService.BuildPlan(findings, DuplicateKeepRules.Default, includeSimilar: true).Removals);
        var batchId = DuplicateCleanupService.Record(result, recovery);

        Assert.Equal(1, result.MovedCount);
        var kept = new XmpSidecarImportService().ImportForImage(Path.Combine(photos, "wide.jpg"));
        Assert.Equal(4, kept.Rating);
        Assert.Equal(["inherited", "own"], kept.FlatKeywords);
        Assert.Equal(0, recovery.RestoreBatch(batchId).FailedCount);
        Assert.Equal(before, Snapshot(photos));
    }

    [Fact]
    public void Quarantine_FileReplacedSinceTheScan_StaysWhereItIs()
    {
        using var temp = TestDirectory.Create();
        var keep = Path.Combine(temp.Path, "a.png");
        var extra = Path.Combine(temp.Path, "b.png");
        WriteImage(keep, MagickColors.Teal);
        File.Copy(keep, extra);
        var service = new DuplicateCleanupService(() => Path.Combine(temp.Path, "quarantine"));
        var removals = DuplicateCleanupService.BuildPlan(service.Scan([temp.Path]).Findings, DuplicateKeepRules.Default, includeSimilar: false).Removals;
        File.WriteAllText(extra, "a new picture");

        var result = service.Quarantine(removals);
        File.Delete(keep);
        var withoutKeep = service.Quarantine(removals);

        Assert.Equal(0, result.MovedCount);
        Assert.Equal(extra, Assert.Single(result.Failed).Path);
        Assert.Equal(1, withoutKeep.FailedCount);
        Assert.Equal("a new picture", File.ReadAllText(extra));
    }

    [Fact]
    public void Recycle_WhenCanceled_LeavesTheKeptFilesSidecarAsItWas()
    {
        using var temp = TestDirectory.Create();
        WriteImage(Path.Combine(temp.Path, "a.png"), MagickColors.Teal);
        File.Copy(Path.Combine(temp.Path, "a.png"), Path.Combine(temp.Path, "b.png"));
        File.Copy(Path.Combine(temp.Path, "a.png"), Path.Combine(temp.Path, "c.png"));
        File.WriteAllText(Path.Combine(temp.Path, "b.png.xmp"), Xmp("xmp:Rating=\"3\""));
        File.WriteAllText(Path.Combine(temp.Path, "c.png.xmp"), Xmp("xmp:Rating=\"5\""));
        var service = new DuplicateCleanupService(() => Path.Combine(temp.Path, "quarantine"));
        var removals = DuplicateCleanupService.BuildPlan(service.Scan([temp.Path]).Findings, DuplicateKeepRules.Default, includeSimilar: false).Removals;

        var result = service.Recycle(removals, path =>
        {
            if (Path.GetFileName(path) == "c.png")
                return RecycleBinDeleteResult.Canceled();
            File.Delete(path);
            return RecycleBinDeleteResult.Deleted(Path.GetFileName(path));
        });

        Assert.True(result.IsCanceled);
        Assert.Equal(["b.png"], result.Recycled.Select(Path.GetFileName));
        Assert.Equal(3, new XmpSidecarImportService().ImportForImage(Path.Combine(temp.Path, "a.png")).Rating);
        Assert.Single(result.Inherited);
    }

    [Fact]
    public void HammingDistance_CountsChangedBits()
    {
        Assert.Equal(4, DuplicateCleanupService.HammingDistance(0b1111UL, 0b0000UL));
    }

    private static DuplicateCleanupCandidate Candidate(
        string name,
        long size,
        long pixels = 1,
        DateTime? captured = null,
        string sha = "same")
        => new(Path.Combine(@"C:\photos", name), name, @"C:\photos", size, "", sha, 1UL, IsReference: false)
        {
            Facts = new DuplicateFileFacts(pixels, captured, null, DuplicateMetadata.Empty)
        };

    private static string Xmp(string attributes, string elements = "")
        => "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
           "<rdf:Description rdf:about=\"\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" " +
           $"xmlns:lr=\"http://ns.adobe.com/lightroom/1.0/\" {attributes}>{elements}</rdf:Description></rdf:RDF></x:xmpmeta>";

    private static string[] Snapshot(string folder)
        => Directory.GetFiles(folder)
            .Order(StringComparer.Ordinal)
            .Select(path => Path.GetFileName(path) + " " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))))
            .ToArray();

    private static void WriteGradient(string path, uint size, Action<MagickImage>? change = null)
    {
        // Each row is one shade, so every size of it looks the same.
        var pixels = new byte[size * size * 3];
        for (var index = 0; index < pixels.Length; index++)
            pixels[index] = (byte)(index / 3 / size * 255 / (size - 1));

        using var image = new MagickImage(pixels, new PixelReadSettings(size, size, StorageType.Char, PixelMapping.RGB));
        image.Quality = 95;
        change?.Invoke(image);
        image.Write(path);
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
