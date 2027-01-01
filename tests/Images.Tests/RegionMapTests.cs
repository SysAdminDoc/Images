using System.Globalization;
using System.IO;
using System.Text;
using System.Xml.Linq;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class RegionMapTests
{
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace MwgRs = "http://www.metadataworkinggroup.com/schemas/regions/";
    private static readonly XNamespace StArea = "http://ns.adobe.com/xmp/sType/Area#";
    private static readonly XNamespace StDim = "http://ns.adobe.com/xap/1.0/sType/Dimensions#";
    private static readonly XNamespace MpReg = "http://ns.microsoft.com/photo/1.2/t/Region#";

    // A 400 x 200 picture with one face at pixels 80-120 by 40-60, saved both ways.
    internal const string Packet = """
        <x:xmpmeta xmlns:x="adobe:ns:meta/">
          <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
            <rdf:Description rdf:about=""
                xmlns:mwg-rs="http://www.metadataworkinggroup.com/schemas/regions/"
                xmlns:stArea="http://ns.adobe.com/xmp/sType/Area#"
                xmlns:stDim="http://ns.adobe.com/xap/1.0/sType/Dimensions#"
                xmlns:MP="http://ns.microsoft.com/photo/1.2/"
                xmlns:MPRI="http://ns.microsoft.com/photo/1.2/t/RegionInfo#"
                xmlns:MPReg="http://ns.microsoft.com/photo/1.2/t/Region#">
              <mwg-rs:Regions rdf:parseType="Resource">
                <mwg-rs:AppliedToDimensions stDim:w="400" stDim:h="200" stDim:unit="pixel" />
                <mwg-rs:RegionList>
                  <rdf:Bag>
                    <rdf:li rdf:parseType="Resource">
                      <mwg-rs:Name>Ann</mwg-rs:Name>
                      <mwg-rs:Type>Face</mwg-rs:Type>
                      <mwg-rs:Area stArea:x="0.25" stArea:y="0.25" stArea:w="0.1" stArea:h="0.1" stArea:unit="normalized" />
                    </rdf:li>
                  </rdf:Bag>
                </mwg-rs:RegionList>
              </mwg-rs:Regions>
              <MP:RegionInfo rdf:parseType="Resource">
                <MPRI:Regions>
                  <rdf:Bag>
                    <rdf:li MPReg:Rectangle="0.2, 0.2, 0.1, 0.1" MPReg:PersonDisplayName="Ann" />
                  </rdf:Bag>
                </MPRI:Regions>
              </MP:RegionInfo>
            </rdf:Description>
          </rdf:RDF>
        </x:xmpmeta>
        """;

    // V140-367: a perspective fix takes each corner it was given to its place, and back.
    [Fact]
    public void Perspective_TakesEachControlPointWhereTheFixPutsIt_AndBack()
    {
        var map = RegionMap.Start(80, 60);
        map.Crop(0, 0, 80, 60);
        double[] points = [10, 8, 0, 0, 70, 2, 99, 0, 78, 58, 99, 74, 4, 52, 0, 74];
        map.Perspective(points, 100, 75);

        Assert.True(map.CanMap);
        Assert.Equal((100, 75), (map.Width, map.Height));
        for (var k = 0; k < 4; k++)
        {
            var (x, y) = map.ToEdited(points[k * 4], points[(k * 4) + 1]);
            Assert.Equal(points[(k * 4) + 2], x, 6);
            Assert.Equal(points[(k * 4) + 3], y, 6);
            var (sourceX, sourceY) = map.ToSource(x, y);
            Assert.Equal(points[k * 4], sourceX, 6);
            Assert.Equal(points[(k * 4) + 1], sourceY, 6);
        }

        var flat = RegionMap.Start(80, 60);
        flat.Perspective([0, 0, 0, 0, 10, 10, 50, 0, 20, 20, 50, 50, 30, 30, 0, 50], 50, 50);
        Assert.False(flat.CanMap);
    }

    [Theory]
    [InlineData("rotate90", 0.75, 0.25, 0.1, 0.1, 200, 400)]
    [InlineData("rotate180", 0.75, 0.75, 0.1, 0.1, 400, 200)]
    [InlineData("rotate270", 0.25, 0.75, 0.1, 0.1, 200, 400)]
    [InlineData("flip-horizontal", 0.75, 0.25, 0.1, 0.1, 400, 200)]
    [InlineData("flip-vertical", 0.25, 0.75, 0.1, 0.1, 400, 200)]
    [InlineData("crop", 0.5, 0.5, 0.2, 0.2, 200, 100)]
    [InlineData("crop-away", -1, -1, 0, 0, 200, 100)]
    [InlineData("stored-turned-right", 0.75, 0.25, 0.1, 0.1, 200, 400)]
    public void RefreshXmp_MovesSavedRegionsWithTheEdit(string edit, double x, double y, double w, double h, int width, int height)
    {
        var map = RegionMap.Start(400, 200);
        var orientation = 1;
        switch (edit)
        {
            case "rotate90": map.Rotate(90, 200, 400); break;
            case "rotate180": map.Rotate(180, 400, 200); break;
            case "rotate270": map.Rotate(270, 200, 400); break;
            case "flip-horizontal": map.FlipHorizontal(); break;
            case "flip-vertical": map.FlipVertical(); break;
            case "crop": map.Crop(0, 0, 200, 100); break;
            case "crop-away": map.Crop(200, 100, 200, 100); break;
            case "stored-turned-right":
                // Saved on a picture stored sideways with orientation 6; the edit only turns it upright.
                map = RegionMap.Start(200, 400);
                orientation = 6;
                break;
        }

        var refreshed = EditedMetadata.RefreshXmp(Encoding.UTF8.GetBytes(Packet), (uint)width, (uint)height, turnedUpright: true, map, orientation);

        var document = XDocument.Parse(Encoding.UTF8.GetString(refreshed!));
        var areas = document.Descendants(MwgRs + "Area").ToList();
        var rectangles = document.Descendants(Rdf + "li").Attributes(MpReg + "Rectangle").ToList();
        if (x < 0)
        {
            Assert.Empty(areas);
            Assert.Empty(rectangles);
            return;
        }

        var area = Assert.Single(areas);
        Assert.Equal([x, y, w, h], new[] { "x", "y", "w", "h" }.Select(name => Number(area.Attribute(StArea + name)!.Value)));
        var rectangle = Assert.Single(rectangles).Value.Split(',').Select(Number).ToArray();
        Assert.Equal([x - (w / 2), y - (h / 2), w, h], rectangle);
        var dimensions = document.Descendants(MwgRs + "AppliedToDimensions").Single();
        Assert.Equal((width.ToString(CultureInfo.InvariantCulture), height.ToString(CultureInfo.InvariantCulture)),
            (dimensions.Attribute(StDim + "w")!.Value, dimensions.Attribute(StDim + "h")!.Value));
    }

    // V140-260: on its own, a Microsoft rectangle on orientation 6 or 8 is stored turned 180 degrees
    // from the MWG convention (PhotoPrism #5994). The face above, at (0.75, 0.25) of the upright
    // 200 x 400 picture, is saved by Microsoft apps at the opposite point to where MWG has it.
    [Theory]
    [InlineData(6, "0.7, 0.7, 0.1, 0.1")]
    [InlineData(8, "0.2, 0.2, 0.1, 0.1")]
    public void RefreshXmp_TurnsAMicrosoftRegionUpright_TheWayMicrosoftAppsSaveIt(int orientation, string stored)
    {
        var packet = $"""
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description rdf:about=""
                    xmlns:MP="http://ns.microsoft.com/photo/1.2/"
                    xmlns:MPRI="http://ns.microsoft.com/photo/1.2/t/RegionInfo#"
                    xmlns:MPReg="http://ns.microsoft.com/photo/1.2/t/Region#">
                  <MP:RegionInfo rdf:parseType="Resource">
                    <MPRI:Regions>
                      <rdf:Bag>
                        <rdf:li MPReg:Rectangle="{stored}" MPReg:PersonDisplayName="Ann" />
                      </rdf:Bag>
                    </MPRI:Regions>
                  </MP:RegionInfo>
                </rdf:Description>
              </rdf:RDF>
            </x:xmpmeta>
            """;

        var refreshed = EditedMetadata.RefreshXmp(Encoding.UTF8.GetBytes(packet), 200, 400, turnedUpright: true, RegionMap.Start(200, 400), orientation);

        var document = XDocument.Parse(Encoding.UTF8.GetString(refreshed!));
        var rectangle = Assert.Single(document.Descendants(Rdf + "li").Attributes(MpReg + "Rectangle")).Value.Split(',').Select(Number);
        Assert.Equal([0.7, 0.2, 0.1, 0.1], rectangle);
    }

    // V140-340: face names can live in the photo's own family.xmp as well as family.jpg.xmp.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Overwrite_MovesRegionsInTheFileAndItsSidecar_AndRestoringPutsThemBack(bool lossless, bool stemSidecar)
    {
        var jpegTran = lossless ? JpegTranRuntime.Inspect() : JpegTranRuntimeStatus.Missing("not here");
        if (lossless && !jpegTran.Available)
            Assert.Skip("jpegtran isn't staged here; scripts/Prepare-JpegTranBundle.ps1 stages it.");

        using var temp = TestDirectory.Create();
        var photo = Path.Combine(temp.Path, "family.jpg");
        // Whole 16-pixel blocks, so jpegtran can turn it without trimming. Quality 50 tells the
        // two paths apart: jpegtran keeps it, a new encode writes 92.
        using (var image = new MagickImage(MagickColors.White, 384, 192) { Format = MagickFormat.Jpeg, Quality = 50 })
        {
            image.SetProfile(new ImageProfile("xmp", Encoding.UTF8.GetBytes(Packet)));
            image.Write(photo);
        }

        var sidecar = stemSidecar ? Path.Combine(temp.Path, "family.xmp") : photo + ".xmp";
        File.WriteAllText(sidecar, Packet);
        var backup = WritebackGuardService.EnsureBackup(photo, WritebackBackupMode.SameFolder);
        var rotate = new EditOperation("r", "rotate", DateTimeOffset.UtcNow, Enabled: true,
            new Dictionary<string, string> { ["degrees"] = "90" });

        ImageExportService.Overwrite(photo, [rotate], jpegTran, jpegTranProcessRunner: null);

        using (var edited = new MagickImage(photo))
        {
            Assert.Equal((192u, 384u, lossless ? 50u : 92u), (edited.Width, edited.Height, edited.Quality));
            Assert.Equal((0.75, 0.25), Center(Encoding.UTF8.GetString(edited.GetProfile("xmp")!.ToByteArray())));
        }

        Assert.Equal((0.75, 0.25), Center(File.ReadAllText(sidecar)));

        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var record = recovery.RecordWriteback(photo, "Rotate", "Turned it", backup);
        Assert.Equal(RecoveryRestoreStatus.Restored, recovery.Restore(record.Id).Status);
        Assert.Equal((0.25, 0.25), Center(File.ReadAllText(sidecar)));
        // A stem sidecar stays the photo's only one.
        Assert.Equal(!stemSidecar, File.Exists(photo + ".xmp"));
    }

    private static (double X, double Y) Center(string packet)
    {
        var area = XDocument.Parse(packet.TrimEnd('\0')).Descendants(MwgRs + "Area").Single();
        return (Math.Round(Number(area.Attribute(StArea + "x")!.Value), 4), Math.Round(Number(area.Attribute(StArea + "y")!.Value), 4));
    }

    private static double Number(string text) => Math.Round(double.Parse(text.Trim(), CultureInfo.InvariantCulture), 6);
}
