using System.Globalization;
using System.Xml.Linq;
using Images.Services;

namespace Images.Tests;

public sealed class FaceMwgRegionServiceTests
{
    [Fact]
    public void BuildDraft_WritesNormalizedMwgFaceAreaWithoutSourcePath()
    {
        var result = new FaceDetectionResult(
            FaceDetectionStatus.Success,
            null,
            @"C:\private\portrait.jpg",
            100,
            80,
            "CPU",
            [new FaceDetection(20, 10, 40, 20, 0.95, [])]);

        var document = FaceMwgRegionService.BuildDraft(result);
        var xml = document.ToString(SaveOptions.DisableFormatting);
        var area = Assert.Single(document.Descendants(), element => element.Name.LocalName == "Area");

        Assert.Equal("Face", Assert.Single(document.Descendants(), element => element.Name.LocalName == "Type").Value);
        Assert.Equal("0.4", area.Attributes().Single(attribute => attribute.Name.LocalName == "x").Value);
        Assert.Equal("0.25", area.Attributes().Single(attribute => attribute.Name.LocalName == "y").Value);
        Assert.DoesNotContain("private", xml, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void Regions_LieOnTheFaceInTheStoredPicture(int orientation)
    {
        using var temp = TestDirectory.Create();
        var path = TurnedPhotos.Write(temp.Path, "portrait.jpg", orientation);
        var face = new FaceDetection(8, 40, 24, 12, 0.95, []);
        var key = new FaceReviewKey(path, 0);

        var draft = FaceMwgRegionService.BuildDraft(new FaceDetectionResult(
            FaceDetectionStatus.Success, null, path, (int)TurnedPhotos.Width, (int)TurnedPhotos.Height, "CPU", [face]));
        Assert.True(FaceReviewService.MergeReviewedRegions(
            [new FaceReviewCandidate(key, face, FaceEmbeddingQuality.Accepted, null, 1)],
            [new FaceReviewEntry(key, FaceReviewDecision.Accepted, "Ada")]).Success);

        var (storedWidth, storedHeight) = orientation >= 5
            ? (TurnedPhotos.Height, TurnedPhotos.Width)
            : (TurnedPhotos.Width, TurnedPhotos.Height);
        var first = TurnedPhotos.ToStored(orientation, 8, 40);
        var last = TurnedPhotos.ToStored(orientation, 31, 51);
        double[] expected =
        [
            (first.X + last.X + 1) / 2.0 / storedWidth,
            (first.Y + last.Y + 1) / 2.0 / storedHeight,
            (Math.Abs(first.X - last.X) + 1.0) / storedWidth,
            (Math.Abs(first.Y - last.Y) + 1.0) / storedHeight,
        ];
        foreach (var document in new[] { draft, XDocument.Load(path + ".xmp") })
        {
            var area = Assert.Single(document.Descendants(), element => element.Name.LocalName == "Area");
            var written = new[] { "x", "y", "w", "h" }
                .Select(name => double.Parse(
                    area.Attributes().Single(attribute => attribute.Name.LocalName == name).Value,
                    CultureInfo.InvariantCulture))
                .ToArray();
            Assert.All(expected.Zip(written), pair => Assert.Equal(pair.First, pair.Second, 5));
        }

        var size = draft.Descendants().Attributes()
            .Where(attribute => attribute.Name.LocalName is "FaceRegionSourceWidth" or "FaceRegionSourceHeight")
            .Select(attribute => attribute.Value);
        Assert.Equal([$"{storedWidth}", $"{storedHeight}"], size);
    }
}
