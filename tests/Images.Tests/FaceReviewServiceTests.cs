using System.IO;
using System.Xml.Linq;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class FaceReviewServiceTests
{
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace MwgRs = "http://www.metadataworkinggroup.com/schemas/regions/";
    private static readonly XNamespace Imv = "https://github.com/SysAdminDoc/Images/ns/1.0/";

    [Fact]
    public void Analyze_ExposesClustersAndQualityWithoutPrivateVectors()
    {
        var detection = new FaceDetection(10, 10, 50, 50, 0.95, []);
        IReadOnlyList<FaceRecognitionResult> Analyze(IReadOnlyList<string> paths) => paths
            .Select(path => new FaceRecognitionResult(
                true,
                null,
                path,
                "CPU",
                path.EndsWith("a.jpg", StringComparison.Ordinal)
                    ? [new FaceEmbedding(path, 0, detection, FaceEmbeddingQuality.Accepted, null, [1, 0])]
                    : [new FaceEmbedding(path, 0, detection, FaceEmbeddingQuality.Accepted, null, [0.99f, 0.02f])]))
            .ToArray();

        var result = FaceReviewService.Analyze(["a.jpg", "b.jpg"], Analyze);

        Assert.Empty(result.Failures);
        Assert.Equal(2, result.Candidates.Count);
        Assert.All(result.Candidates, candidate => Assert.Equal(1, candidate.ClusterId));
        Assert.DoesNotContain(
            typeof(FaceReviewCandidate).GetProperties(),
            property => property.Name.Contains("Vector", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Analyze_UsesOneBatchDelegateAndStopsBeforePublishingCanceledResults()
    {
        using var cancellation = new CancellationTokenSource();
        var invocations = 0;
        IReadOnlyList<FaceRecognitionResult> Analyze(IReadOnlyList<string> paths)
        {
            invocations++;
            cancellation.Cancel();
            return paths
                .Select(path => new FaceRecognitionResult(true, null, path, "CPU", []))
                .ToArray();
        }

        Assert.Throws<OperationCanceledException>(() =>
            FaceReviewService.Analyze(["a.jpg", "b.jpg"], Analyze, cancellation.Token));
        Assert.Equal(1, invocations);
    }

    [Fact]
    public void CanMerge_RequiresDecisionForEveryRegionAndNamesForAcceptedRegions()
    {
        var candidates = new[] { Candidate("a.jpg", 0), Candidate("a.jpg", 1) };

        Assert.False(FaceReviewService.CanMerge(candidates,
            [Review("a.jpg", 0, FaceReviewDecision.Accepted, "Ada")], out var missing));
        Assert.Contains("Every", missing, StringComparison.OrdinalIgnoreCase);

        Assert.False(FaceReviewService.CanMerge(candidates,
            [
                Review("a.jpg", 0, FaceReviewDecision.Accepted, " "),
                Review("a.jpg", 1, FaceReviewDecision.Rejected, null),
            ], out var unnamed));
        Assert.Contains("name", unnamed, StringComparison.OrdinalIgnoreCase);

        Assert.True(FaceReviewService.CanMerge(candidates,
            [
                Review("a.jpg", 0, FaceReviewDecision.Accepted, "Ada"),
                Review("a.jpg", 1, FaceReviewDecision.Rejected, null),
            ], out _));
    }

    [Fact]
    public void MergeReviewedRegions_PreservesForeignMetadataAndWritesOnlyAcceptedFaces()
    {
        using var temp = TestDirectory.Create();
        var imagePath = WriteImage(temp.Path, "photo.jpg", 200, 100);
        var sidecarPath = imagePath + ".xmp";
        File.WriteAllText(sidecarPath, $$"""
            <x:xmpmeta xmlns:x="adobe:ns:meta/" xmlns:rdf="{{Rdf}}" xmlns:mwg-rs="{{MwgRs}}">
              <rdf:RDF><rdf:Description custom="preserved"><mwg-rs:Regions rdf:parseType="Resource"><mwg-rs:RegionList><rdf:Bag>
                <rdf:li rdf:parseType="Resource"><mwg-rs:Name>Foreign</mwg-rs:Name><mwg-rs:Type>Face</mwg-rs:Type></rdf:li>
              </rdf:Bag></mwg-rs:RegionList></mwg-rs:Regions></rdf:Description></rdf:RDF>
            </x:xmpmeta>
            """);
        var candidates = new[] { Candidate(imagePath, 0), Candidate(imagePath, 1, x: 100) };
        var reviews = new[]
        {
            Review(imagePath, 0, FaceReviewDecision.Accepted, "Ada"),
            Review(imagePath, 1, FaceReviewDecision.Rejected, null),
        };

        var result = FaceReviewService.MergeReviewedRegions(candidates, reviews);

        Assert.True(result.Success);
        var document = XDocument.Load(sidecarPath);
        Assert.Equal("preserved", document.Descendants(Rdf + "Description").Single().Attribute("custom")?.Value);
        var regions = document.Descendants(Rdf + "li").ToArray();
        Assert.Equal(2, regions.Length);
        Assert.Contains(regions, region => region.Element(MwgRs + "Name")?.Value == "Foreign");
        var reviewed = Assert.Single(regions, region => region.Attribute(Imv + "FaceReviewSource")?.Value == "Images");
        Assert.Equal("Ada", reviewed.Element(MwgRs + "Name")?.Value);
        var area = reviewed.Element(MwgRs + "Area")!;
        Assert.Equal("0.175", area.Attribute(XName.Get("x", "http://ns.adobe.com/xmp/sType/Area#"))?.Value);
    }

    [Fact]
    public void MergeReviewedRegions_ReplacesOnlyPriorImagesOwnedRegions()
    {
        using var temp = TestDirectory.Create();
        var imagePath = WriteImage(temp.Path, "photo.jpg", 200, 100);
        var candidates = new[] { Candidate(imagePath, 0) };

        Assert.True(FaceReviewService.MergeReviewedRegions(
            candidates,
            [Review(imagePath, 0, FaceReviewDecision.Accepted, "Old name")]).Success);
        Assert.True(FaceReviewService.MergeReviewedRegions(
            candidates,
            [Review(imagePath, 0, FaceReviewDecision.Accepted, "New name")]).Success);

        var document = XDocument.Load(imagePath + ".xmp");
        var reviewed = document.Descendants(Rdf + "li")
            .Where(region => region.Attribute(Imv + "FaceReviewSource")?.Value == "Images")
            .ToArray();
        Assert.Equal("New name", Assert.Single(reviewed).Element(MwgRs + "Name")?.Value);
    }

    [Fact]
    public void MergeReviewedRegions_DoesNotWriteUntilReviewGatePasses()
    {
        using var temp = TestDirectory.Create();
        var imagePath = WriteImage(temp.Path, "photo.jpg", 200, 100);
        var result = FaceReviewService.MergeReviewedRegions(
            [Candidate(imagePath, 0)],
            [Review(imagePath, 0, FaceReviewDecision.Pending, null)]);

        Assert.False(result.Success);
        Assert.False(File.Exists(imagePath + ".xmp"));
    }

    [Fact]
    public void RenamePerson_RenamesReviewedFacesAcrossSidecars_AsOneUndoableChange()
    {
        using var temp = TestDirectory.Create();
        var first = WriteImage(temp.Path, "first.jpg", 200, 100);
        var second = WriteImage(temp.Path, "second.jpg", 200, 100);
        var untouched = WriteImage(temp.Path, "third.jpg", 200, 100);
        Assert.True(FaceReviewService.MergeReviewedRegions(
            [Candidate(first, 0), Candidate(first, 1, x: 100), Candidate(second, 0), Candidate(untouched, 0)],
            [
                Review(first, 0, FaceReviewDecision.Accepted, "Bob"),
                Review(first, 1, FaceReviewDecision.Accepted, "Ann"),
                Review(second, 0, FaceReviewDecision.Accepted, "bob"),
                Review(untouched, 0, FaceReviewDecision.Accepted, "Ann"),
            ]).Success);
        // A name another program wrote stays as it was.
        var secondSidecar = XDocument.Load(second + ".xmp");
        secondSidecar.Descendants(Rdf + "Bag").Single().Add(
            new XElement(Rdf + "li", new XElement(MwgRs + "Name", "Bob"), new XElement(MwgRs + "Type", "Face")));
        secondSidecar.Save(second + ".xmp");
        var before = new[] { first, second, untouched }.ToDictionary(path => path, path => File.ReadAllBytes(path + ".xmp"));

        var rename = FaceReviewService.RenamePerson([first, second, untouched, first], " Bob ", "Robert");

        Assert.Equal((2, 2, 0), (rename.RenamedFaces, rename.Sidecars.Count, rename.FailedSidecars));
        Assert.Equal(["Ann", "Robert"], ReviewedNames(first));
        Assert.Equal(["Robert"], ReviewedNames(second));
        Assert.Contains(XDocument.Load(second + ".xmp").Descendants(MwgRs + "Name"), name => name.Value == "Bob");
        Assert.Equal(before[untouched], File.ReadAllBytes(untouched + ".xmp"));

        Assert.Equal((2, 0), FaceReviewService.UndoRename(rename));
        Assert.Equal(before[first], File.ReadAllBytes(first + ".xmp"));
        Assert.Equal(before[second], File.ReadAllBytes(second + ".xmp"));
    }

    [Fact]
    public void UndoRename_LeavesASidecarThatChangedSinceAlone()
    {
        using var temp = TestDirectory.Create();
        var photo = WriteImage(temp.Path, "photo.jpg", 200, 100);
        Assert.True(FaceReviewService.MergeReviewedRegions(
            [Candidate(photo, 0)],
            [Review(photo, 0, FaceReviewDecision.Accepted, "Bob")]).Success);
        var rename = FaceReviewService.RenamePerson([photo], "Bob", "Robert");
        Assert.True(FaceReviewService.MergeReviewedRegions(
            [Candidate(photo, 0)],
            [Review(photo, 0, FaceReviewDecision.Accepted, "Rob")]).Success);

        Assert.Equal((0, 1), FaceReviewService.UndoRename(rename));
        Assert.Equal(["Rob"], ReviewedNames(photo));
    }

    [Fact]
    public void SuggestedNames_OffersNamesOnFileAndTheCatalogsPeople_OncePerPerson()
    {
        var names = FaceReviewService.SuggestedNames(
            ["Jane Doe", null, " ", "Bob"],
            ["person:jane-doe", "person:ada-lovelace", "place:paris"]);

        Assert.Equal(["Ada Lovelace", "Bob", "Jane Doe"], names);
        Assert.Equal(["Jane Doe"], FaceReviewService.MatchNames(names, "ja", 6));
        Assert.Equal(["Ada Lovelace", "Jane Doe"], FaceReviewService.MatchNames(names, "a", 6));
        Assert.Empty(FaceReviewService.MatchNames(names, "bob", 6));
    }

    [Fact]
    public void TheCatalogsPeople_AreTheNamesItsSearchFinds_WithTheirPhotos()
    {
        using var temp = TestDirectory.Create();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var photo = WriteImage(folder, "photo.jpg", 200, 100);
        WriteImage(folder, "other.jpg", 200, 100);
        Assert.True(FaceReviewService.MergeReviewedRegions(
            [Candidate(photo, 0)],
            [Review(photo, 0, FaceReviewDecision.Accepted, "Jane Doe")]).Success);
        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        catalog.Rebuild([folder]);

        Assert.Equal(["person:jane-doe"], catalog.GetPersonTags());
        Assert.Equal([photo], catalog.GetPathsWithTag("person:jane-doe"));
        Assert.Equal(["Jane Doe"], FaceReviewService.SuggestedNames([], catalog.GetPersonTags()));
    }

    [Fact]
    public void SameNameInOnePhoto_FlagsTwoFacesNamedAlikeInOnePhotoOnly()
    {
        var flagged = FaceReviewService.SameNameInOnePhoto(
        [
            Review("a.jpg", 0, FaceReviewDecision.Accepted, "Ada"),
            Review("A.JPG", 1, FaceReviewDecision.Pending, " ada "),
            Review("a.jpg", 2, FaceReviewDecision.Rejected, "Ada"),
            Review("b.jpg", 0, FaceReviewDecision.Accepted, "Ada"),
        ]);

        Assert.Equal(2, flagged.Count);
        Assert.Contains(new FaceReviewKey("a.jpg", 0), flagged);
        Assert.Contains(new FaceReviewKey("a.jpg", 1), flagged);
    }

    private static string[] ReviewedNames(string imagePath)
        => XDocument.Load(imagePath + ".xmp").Descendants(Rdf + "li")
            .Where(region => region.Attribute(Imv + "FaceReviewSource")?.Value == "Images")
            .Select(region => region.Element(MwgRs + "Name")!.Value)
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static FaceReviewCandidate Candidate(string path, int faceIndex, double x = 10) => new(
        new FaceReviewKey(path, faceIndex),
        new FaceDetection(x, 10, 50, 40, 0.9, []),
        FaceEmbeddingQuality.Accepted,
        null,
        1);

    private static FaceReviewEntry Review(
        string path,
        int faceIndex,
        FaceReviewDecision decision,
        string? name) => new(new FaceReviewKey(path, faceIndex), decision, name);

    private static string WriteImage(string folder, string fileName, uint width, uint height)
    {
        var path = Path.Combine(folder, fileName);
        using var image = new MagickImage(MagickColors.SkyBlue, width, height);
        image.Write(path, MagickFormat.Jpeg);
        return path;
    }
}
