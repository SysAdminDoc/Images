using System.IO;
using System.Security.Cryptography;
using System.Text;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class PeopleRegionsTests
{
    private const string LivePhotoGalleryXmp = """
        <x:xmpmeta xmlns:x="adobe:ns:meta/">
          <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
            <rdf:Description rdf:about="" xmlns:MP="http://ns.microsoft.com/photo/1.2/"
                xmlns:MPRI="http://ns.microsoft.com/photo/1.2/t/RegionInfo#"
                xmlns:MPReg="http://ns.microsoft.com/photo/1.2/t/Region#">
              <MP:RegionInfo rdf:parseType="Resource">
                <MPRI:Regions>
                  <rdf:Bag>
                    <rdf:li>
                      <rdf:Description MPReg:Rectangle="0.1, 0.2, 0.2, 0.3" MPReg:PersonDisplayName="Jane Doe"/>
                    </rdf:li>
                    <rdf:li rdf:parseType="Resource">
                      <MPReg:Rectangle>0.6, 0.2, 0.2, 0.3</MPReg:Rectangle>
                      <MPReg:PersonDisplayName>Bob Smith</MPReg:PersonDisplayName>
                    </rdf:li>
                  </rdf:Bag>
                </MPRI:Regions>
              </MP:RegionInfo>
            </rdf:Description>
          </rdf:RDF>
        </x:xmpmeta>
        """;

    private const string MwgSidecar = """
        <x:xmpmeta xmlns:x="adobe:ns:meta/">
          <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
            <rdf:Description rdf:about="" xmlns:mwg-rs="http://www.metadataworkinggroup.com/schemas/regions/"
                xmlns:stArea="http://ns.adobe.com/xmp/sType/Area#">
              <mwg-rs:Regions rdf:parseType="Resource">
                <mwg-rs:RegionList>
                  <rdf:Bag>
                    <rdf:li rdf:parseType="Resource">
                      <mwg-rs:Type>Face</mwg-rs:Type>
                      <mwg-rs:Name>Ann Lee</mwg-rs:Name>
                      <mwg-rs:Area stArea:x="0.5" stArea:y="0.8" stArea:w="0.1" stArea:h="0.1" stArea:unit="normalized"/>
                    </rdf:li>
                    <rdf:li rdf:parseType="Resource">
                      <mwg-rs:Type>Pet</mwg-rs:Type>
                      <mwg-rs:Name>Rex</mwg-rs:Name>
                    </rdf:li>
                  </rdf:Bag>
                </mwg-rs:RegionList>
              </mwg-rs:Regions>
            </rdf:Description>
          </rdf:RDF>
        </x:xmpmeta>
        """;

    [Fact]
    public void LivePhotoGalleryNames_PrefillFaceReview_AndAreFoundByASearch_WithoutRewritingTheFile()
    {
        using var temp = TestDirectory.Create();
        var photo = Path.Combine(temp.Path, "photo.jpg");
        using (var image = new MagickImage(MagickColors.Teal, 400, 300))
        {
            image.SetProfile(new XmpProfile(Encoding.UTF8.GetBytes(LivePhotoGalleryXmp)));
            image.Write(photo, MagickFormat.Jpeg);
        }
        File.WriteAllText(photo + ".xmp", MwgSidecar);
        var before = SHA256.HashData(File.ReadAllBytes(photo));

        // Jane's box is x 40-120, y 60-150 on the 400 x 300 picture; the second face is in no box.
        FaceDetection janeFace = new(60, 80, 40, 50, 0.99, []);
        FaceDetection stranger = new(300, 250, 40, 40, 0.99, []);
        var analysis = FaceReviewService.Analyze(
            [photo],
            paths => [new FaceRecognitionResult(true, null, paths[0], "test", [
                new FaceEmbedding(paths[0], 0, janeFace, FaceEmbeddingQuality.Accepted, null, [1f, 0f]),
                new FaceEmbedding(paths[0], 1, stranger, FaceEmbeddingQuality.Accepted, null, [0f, 1f])])]);

        Assert.Equal("Jane Doe", analysis.Candidates.Single(c => c.Key.FaceIndex == 0).KnownName);
        Assert.Null(analysis.Candidates.Single(c => c.Key.FaceIndex == 1).KnownName);

        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        var asset = Assert.Single(catalog.Rebuild([temp.Path]).Assets);
        Assert.Contains("person:jane-doe", asset.Tags);
        Assert.Contains("person:bob-smith", asset.Tags);
        Assert.Contains("person:ann-lee", asset.Tags);
        Assert.DoesNotContain("person:rex", asset.Tags);
        Assert.Equal(photo, Assert.Single(catalog.Search("jane").Assets).SourcePath);

        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(photo)));
    }

    [Fact]
    public void Upright_UndoesTheOrientationTag_TheWayFaceRegionsAreWritten()
    {
        PeopleRegion stored = new("Jane Doe", 0.1, 0.2, 0.2, 0.3);

        // Orientation 6 turns the stored picture a quarter clockwise: a stored point (x, y) shows at (1 - y, x).
        var turned = PeopleRegions.Upright(stored, Orientation.RightTop);
        Assert.Equal((0.5, 0.1, 0.3, 0.2), (Math.Round(turned.Left, 6), Math.Round(turned.Top, 6), turned.Width, turned.Height));

        var mirrored = PeopleRegions.Upright(stored, Orientation.TopRight);
        Assert.Equal((0.7, 0.2), (Math.Round(mirrored.Left, 6), Math.Round(mirrored.Top, 6)));
    }

    // V140-260: Microsoft apps save the rectangle turned 180 degrees from the MWG convention on
    // orientations 6 and 8 (PhotoPrism #5994). On both pictures below Jane's face is centred at
    // (0.3, 0.2) of the upright 300 x 400 picture: MWG stores that at (0.2, 0.7) for orientation 6
    // and (0.8, 0.3) for orientation 8, and Microsoft at the opposite points.
    [Theory]
    [InlineData(Orientation.RightTop, "0.75, 0.25, 0.1, 0.1", 0.2, 0.7)]
    [InlineData(Orientation.LeftBottom, "0.15, 0.65, 0.1, 0.1", 0.8, 0.3)]
    public void AMicrosoftRegion_OnAPictureTurnedAQuarter_LandsOnTheFace_AndAnMwgRegionStaysAsItWas(
        Orientation orientation, string microsoftRectangle, double mwgX, double mwgY)
    {
        var face = new FaceDetection(70, 60, 40, 40, 0.99, []);
        var mwg = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"""
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description rdf:about="" xmlns:mwg-rs="http://www.metadataworkinggroup.com/schemas/regions/"
                    xmlns:stArea="http://ns.adobe.com/xmp/sType/Area#">
                  <mwg-rs:Regions rdf:parseType="Resource">
                    <mwg-rs:RegionList>
                      <rdf:Bag>
                        <rdf:li rdf:parseType="Resource">
                          <mwg-rs:Type>Face</mwg-rs:Type>
                          <mwg-rs:Name>Jane Doe</mwg-rs:Name>
                          <mwg-rs:Area stArea:x="{mwgX}" stArea:y="{mwgY}" stArea:w="0.1" stArea:h="0.1" stArea:unit="normalized"/>
                        </rdf:li>
                      </rdf:Bag>
                    </mwg-rs:RegionList>
                  </mwg-rs:Regions>
                </rdf:Description>
              </rdf:RDF>
            </x:xmpmeta>
            """);

        foreach (var xmp in new[] { MicrosoftXmp(("Jane Doe", microsoftRectangle)), mwg })
        {
            var regions = PeopleRegions.Read(System.Xml.Linq.XDocument.Parse(xmp), orientation);
            var people = new PeopleOnFile(regions, orientation, 300, 400);
            Assert.Equal("Jane Doe", PeopleRegions.NameFor(people, face));
        }
    }

    [Fact]
    public void ANamelessRegionCoveringThePicture_IsNotAFace()
    {
        // Windows Phone saves the whole picture as a region with no name, in both formats.
        var microsoft = PeopleRegions.Read(System.Xml.Linq.XDocument.Parse(MicrosoftXmp((null, "0, 0, 1, 1"))), Orientation.RightTop);
        var mwg = PeopleRegions.Read(System.Xml.Linq.XDocument.Parse("""
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description rdf:about="" xmlns:mwg-rs="http://www.metadataworkinggroup.com/schemas/regions/"
                    xmlns:stArea="http://ns.adobe.com/xmp/sType/Area#">
                  <mwg-rs:Regions rdf:parseType="Resource">
                    <mwg-rs:RegionList>
                      <rdf:Bag>
                        <rdf:li rdf:parseType="Resource">
                          <mwg-rs:Area stArea:x="0.5" stArea:y="0.5" stArea:w="1" stArea:h="1" stArea:unit="normalized"/>
                        </rdf:li>
                      </rdf:Bag>
                    </mwg-rs:RegionList>
                  </mwg-rs:Regions>
                </rdf:Description>
              </rdf:RDF>
            </x:xmpmeta>
            """), Orientation.RightTop);

        Assert.Empty(microsoft);
        Assert.Empty(mwg);
        Assert.Null(PeopleRegions.NameFor(new PeopleOnFile([.. microsoft, .. mwg], Orientation.RightTop, 300, 400), new FaceDetection(130, 180, 40, 40, 0.99, [])));
    }

    // V140-302: Lumia phones save the whole frame as a region named "LumiaOriginalROI". A name
    // doesn't make it a face, in either format, while a named region on a face still is one.
    [Fact]
    public void ANamedRegionCoveringThePicture_IsNotAFace_AndANamedRegionOnAFaceStillIs()
    {
        var xmp = MixedXmp(("LumiaOriginalROI", "0, 0, 1, 1"),
            ("LumiaOriginalROI", WholeFrameArea),
            ("Jane Doe", "stArea:x=\"0.3\" stArea:y=\"0.2\" stArea:w=\"0.1\" stArea:h=\"0.1\""));

        var regions = PeopleRegions.Read(System.Xml.Linq.XDocument.Parse(xmp));

        Assert.Equal("Jane Doe", Assert.Single(regions).Name);
        var people = new PeopleOnFile(regions, Orientation.TopLeft, 300, 400);
        Assert.Equal("Jane Doe", PeopleRegions.NameFor(people, new FaceDetection(70, 60, 40, 40, 0.99, [])));
        Assert.Null(PeopleRegions.NameFor(people, new FaceDetection(200, 300, 40, 40, 0.99, [])));
    }

    [Fact]
    public void ANamedRegionCoveringThePicture_DoesNotStopAMicrosoftRectangleTurning()
    {
        // The orientation 6 picture above, with Lumia's named whole-frame region beside Jane's
        // rectangle. It isn't a named face, so the rectangle still takes the Microsoft turn.
        var xmp = MixedXmp(("Jane Doe", "0.75, 0.25, 0.1, 0.1"), ("LumiaOriginalROI", WholeFrameArea));

        var regions = PeopleRegions.Read(System.Xml.Linq.XDocument.Parse(xmp), Orientation.RightTop);

        var people = new PeopleOnFile(regions, Orientation.RightTop, 300, 400);
        Assert.Equal("Jane Doe", PeopleRegions.NameFor(people, new FaceDetection(70, 60, 40, 40, 0.99, [])));
    }

    private const string WholeFrameArea = "stArea:x=\"0.5\" stArea:y=\"0.5\" stArea:w=\"1\" stArea:h=\"1\"";

    /// <summary>One packet with a Microsoft rectangle and untyped MWG regions (their stArea attributes).</summary>
    private static string MixedXmp((string Name, string Rectangle) microsoft, params (string Name, string Area)[] mwg)
    {
        var items = string.Concat(mwg.Select(region =>
            $"<rdf:li rdf:parseType=\"Resource\"><mwg-rs:Name>{region.Name}</mwg-rs:Name><mwg-rs:Area {region.Area} stArea:unit=\"normalized\"/></rdf:li>"));
        return $"""
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description rdf:about="" xmlns:MP="http://ns.microsoft.com/photo/1.2/"
                    xmlns:MPRI="http://ns.microsoft.com/photo/1.2/t/RegionInfo#"
                    xmlns:MPReg="http://ns.microsoft.com/photo/1.2/t/Region#"
                    xmlns:mwg-rs="http://www.metadataworkinggroup.com/schemas/regions/"
                    xmlns:stArea="http://ns.adobe.com/xmp/sType/Area#">
                  <MP:RegionInfo rdf:parseType="Resource">
                    <MPRI:Regions>
                      <rdf:Bag>
                        <rdf:li>
                          <rdf:Description MPReg:Rectangle="{microsoft.Rectangle}" MPReg:PersonDisplayName="{microsoft.Name}"/>
                        </rdf:li>
                      </rdf:Bag>
                    </MPRI:Regions>
                  </MP:RegionInfo>
                  <mwg-rs:Regions rdf:parseType="Resource">
                    <mwg-rs:RegionList>
                      <rdf:Bag>{items}</rdf:Bag>
                    </mwg-rs:RegionList>
                  </mwg-rs:Regions>
                </rdf:Description>
              </rdf:RDF>
            </x:xmpmeta>
            """;
    }

    private static string MicrosoftXmp((string? Name, string Rectangle) region)
    {
        var name = region.Name is null ? "" : $" MPReg:PersonDisplayName=\"{region.Name}\"";
        return $"""
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description rdf:about="" xmlns:MP="http://ns.microsoft.com/photo/1.2/"
                    xmlns:MPRI="http://ns.microsoft.com/photo/1.2/t/RegionInfo#"
                    xmlns:MPReg="http://ns.microsoft.com/photo/1.2/t/Region#">
                  <MP:RegionInfo rdf:parseType="Resource">
                    <MPRI:Regions>
                      <rdf:Bag>
                        <rdf:li>
                          <rdf:Description MPReg:Rectangle="{region.Rectangle}"{name}/>
                        </rdf:li>
                      </rdf:Bag>
                    </MPRI:Regions>
                  </MP:RegionInfo>
                </rdf:Description>
              </rdf:RDF>
            </x:xmpmeta>
            """;
    }
}
