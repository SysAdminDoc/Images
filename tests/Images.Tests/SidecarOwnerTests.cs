using System.IO;
using System.Xml.Linq;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

/// <summary>
/// V140-250: a JPEG shot along with a RAW file shares its name, and the shared photo.xmp holds the
/// RAW's edits. Every writer gives the JPEG a sidecar of its own instead of changing that one.
/// </summary>
public sealed class SidecarOwnerTests
{
    [Fact]
    public void SidecarPathFor_SkipsASharedSidecarThatBelongsToTheRaw()
    {
        using var temp = TestDirectory.Create();
        var (jpeg, raw, shared) = RawPlusJpeg(temp);

        Assert.Equal(jpeg + ".xmp", SidecarCompanionFiles.SidecarPathFor(jpeg));
        Assert.Equal(shared, SidecarCompanionFiles.SidecarPathFor(raw));

        // On its own, a JPEG owns the sidecar named after it.
        File.Delete(raw);
        Assert.Equal(shared, SidecarCompanionFiles.SidecarPathFor(jpeg));
    }

    // V140-339: a photo whose metadata lives in its own photo.xmp keeps it after an edit or a tag
    // export, since a new photo.jpg.xmp would be read first from then on.
    [Fact]
    public void EditStackAndTagExport_ForALoneJpeg_GoIntoItsOwnStemSidecar()
    {
        using var temp = TestDirectory.Create();
        var jpeg = GpsJpeg(temp.Path);
        var stem = temp.WriteFile("photo.xmp",
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
            "<rdf:Description rdf:about=\"\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmp:Rating=\"4\" /></rdf:RDF></x:xmpmeta>");

        Assert.True(new NonDestructiveEditService().AppendOperation(jpeg, "flip-horizontal").Success);
        var exported = new TagGraphService(storePath: null).ExportSidecarTags(jpeg, ["harbor"], includeParents: false);

        Assert.False(File.Exists(jpeg + ".xmp"));
        Assert.Equal(stem, exported.SidecarPath);
        Assert.Equal(4, XmpRating.Read(XDocument.Load(stem), minRating: -1));
        Assert.Equal(new PhotoFlags(4, null, PhotoPick.None), new PhotoFlagService(() => null).Read(jpeg));
        Assert.Single(new NonDestructiveEditService().LoadSnapshot(jpeg).Operations);
    }

    [Fact]
    public void Flag_ForTheJpeg_GoesInItsOwnSidecar()
    {
        using var temp = TestDirectory.Create();
        var (jpeg, raw, shared) = RawPlusJpeg(temp);
        var before = File.ReadAllBytes(shared);
        var flags = new PhotoFlagService(() => null);

        Assert.Equal(PhotoFlags.Empty, flags.Read(jpeg));
        flags.SetRating(jpeg, 5);

        Assert.Equal(before, File.ReadAllBytes(shared));
        Assert.Equal(5, XmpRating.Read(XDocument.Load(jpeg + ".xmp"), minRating: -1));
        Assert.Equal(new PhotoFlags(2, null, PhotoPick.None), flags.Read(raw));
    }

    [Fact]
    public void StripLocation_OfTheJpeg_LeavesTheRawsSidecarAlone()
    {
        using var temp = TestDirectory.Create();
        var (jpeg, _, shared) = RawPlusJpeg(temp);
        var before = File.ReadAllBytes(shared);

        var result = JpegMetadataRewriteTests.Writer(temp.Path).StripLocation(jpeg, "Strip location", "batch");

        Assert.True(result.RemovedFromPhoto > 0);
        Assert.False(result.SidecarCleared);
        Assert.Null(result.SidecarFailure);
        Assert.Equal(before, File.ReadAllBytes(shared));
        Assert.False(File.Exists(jpeg + ".xmp"));
        Assert.False(MetadataWriteService.Read(jpeg).ContainsKey(MetadataField.Location));
    }

    [Fact]
    public void StripLocation_WhenTheSidecarCantBeWritten_KeepsTheUndoForThePhoto()
    {
        using var temp = TestDirectory.Create();
        var jpeg = GpsJpeg(temp.Path);
        var original = File.ReadAllBytes(jpeg);
        var sidecar = jpeg + ".xmp";
        var document = XmpFieldEditor.CreatePacket(wrapped: false);
        XmpFieldEditor.Apply(document, new Dictionary<MetadataField, string> { [MetadataField.Location] = "45.4375, 12.3358" });
        SidecarWriter.SaveAtomically(document, sidecar);
        var sidecarBytes = File.ReadAllBytes(sidecar);
        File.SetAttributes(sidecar, FileAttributes.ReadOnly);
        var writer = JpegMetadataRewriteTests.Writer(temp.Path);
        try
        {
            var result = writer.StripLocation(jpeg, "Strip location", "batch");

            Assert.True(result.RemovedFromPhoto > 0);
            Assert.IsType<UnauthorizedAccessException>(result.SidecarFailure);
            Assert.True(result.Undoable);
            Assert.NotEqual(original, File.ReadAllBytes(jpeg));
            Assert.Equal(sidecarBytes, File.ReadAllBytes(sidecar));

            Assert.Equal((1, 0), writer.Undo("batch"));
            Assert.Equal(original, File.ReadAllBytes(jpeg));
        }
        finally
        {
            File.SetAttributes(sidecar, FileAttributes.Normal);
        }
    }

    [Fact]
    public void TakeoutDetails_ForTheJpeg_GoInItsOwnSidecar()
    {
        using var temp = TestDirectory.Create();
        var (jpeg, _, shared) = RawPlusJpeg(temp);
        File.WriteAllText(jpeg + ".json", """{"title":"photo.jpg","description":"Beach day","photoTakenTime":{"timestamp":"1600000000"}}""");
        var before = File.ReadAllBytes(shared);
        var service = new GoogleTakeoutImportService(
            new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery")),
            new SettingsService(Path.Combine(temp.Path, "settings.db")));

        var result = service.Apply(GoogleTakeoutImportService.Plan(temp.Path));

        Assert.Equal((1, 0), (result.Written, result.Failed));
        Assert.Equal(before, File.ReadAllBytes(shared));
        Assert.Equal("Beach day", XmpFieldEditor.Read(XDocument.Load(jpeg + ".xmp"))[MetadataField.Description]);
    }

    [Fact]
    public void FaceRegions_ForTheJpeg_GoInItsOwnSidecar()
    {
        using var temp = TestDirectory.Create();
        var (jpeg, _, shared) = RawPlusJpeg(temp);
        var before = File.ReadAllBytes(shared);
        var key = new FaceReviewKey(jpeg, 0);

        var result = FaceReviewService.MergeReviewedRegions(
            [new FaceReviewCandidate(key, new FaceDetection(10, 10, 20, 16, 0.9, []), FaceEmbeddingQuality.Accepted, null, 1)],
            [new FaceReviewEntry(key, FaceReviewDecision.Accepted, "Ada")]);

        Assert.True(result.Success);
        Assert.Equal(before, File.ReadAllBytes(shared));
        Assert.Contains("Ada", File.ReadAllText(jpeg + ".xmp"), StringComparison.Ordinal);
    }

    [Fact]
    public void FieldWrite_ForAPngBesideTheRaw_GoesInItsOwnSidecar()
    {
        using var temp = TestDirectory.Create();
        var (_, _, shared) = RawPlusJpeg(temp);
        var png = Path.Combine(temp.Path, "photo.png");
        using (var image = new MagickImage(MagickColors.Teal, 8, 8))
            image.Write(png, MagickFormat.Png);
        var before = File.ReadAllBytes(shared);

        var result = JpegMetadataRewriteTests.Writer(temp.Path).Write(
            png, new Dictionary<MetadataField, string> { [MetadataField.Description] = "Harbor" }, "Details", "batch");

        Assert.Equal(png + ".xmp", result.TargetPath);
        Assert.Equal(before, File.ReadAllBytes(shared));
        Assert.Equal("Harbor", MetadataWriteService.Read(png)[MetadataField.Description]);
    }

    // V140-297: the readers take the sidecar the writers use, so the JPEG shows none of the RAW's
    // rating, keywords or faces until it has a sidecar of its own.
    [Fact]
    public void Readers_ForTheJpeg_SkipTheRawsSidecar_UntilTheJpegIsAlone()
    {
        using var temp = TestDirectory.Create();
        var jpeg = GpsJpeg(temp.Path);
        var raw = temp.WriteFile("photo.cr3", "raw");
        var shared = temp.WriteFile("photo.xmp", SharedRawSidecar);
        var tagGraph = new TagGraphService(Path.Combine(temp.Path, "tag-graph.json"));

        Assert.Empty(PeopleRegions.ReadFile(jpeg).Regions);
        Assert.False(tagGraph.ImportSidecarTags(jpeg).Success);
        var rawImport = tagGraph.ImportSidecarTags(raw);
        Assert.Equal((true, shared), (rawImport.Success, rawImport.SidecarPath));
        Assert.Contains("harbor", rawImport.Tags);

        var index = AssetSmartFilterService.BuildIndex([jpeg, raw], readPalette: false, findDuplicates: false);
        var jpegItem = Assert.Single(index, item => item.FileName == "photo.jpg");
        Assert.Null(jpegItem.Rating);
        Assert.Empty(jpegItem.Tags);
        Assert.Equal(0, jpegItem.FaceCount);
        var rawItem = Assert.Single(index, item => item.FileName == "photo.cr3");
        Assert.Equal(3, rawItem.Rating);
        Assert.Equal(1, rawItem.FaceCount);
        Assert.Contains("Harbor", rawItem.Tags);

        // On its own, the JPEG owns photo.xmp and every reader takes it.
        File.Delete(raw);
        Assert.Equal("Ada Lovelace", Assert.Single(PeopleRegions.ReadFile(jpeg).Regions).Name);
        Assert.True(tagGraph.ImportSidecarTags(jpeg).Success);
        Assert.Equal(3, Assert.Single(AssetSmartFilterService.BuildIndex([jpeg], readPalette: false, findDuplicates: false)).Rating);
    }

    /// <summary>A RAW file's photo.xmp with a rating, a keyword and a named face.</summary>
    internal const string SharedRawSidecar = """
        <x:xmpmeta xmlns:x="adobe:ns:meta/">
          <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
            <rdf:Description rdf:about="" xmlns:xmp="http://ns.adobe.com/xap/1.0/" xmlns:dc="http://purl.org/dc/elements/1.1/"
                xmlns:mwg-rs="http://www.metadataworkinggroup.com/schemas/regions/" xmlns:stArea="http://ns.adobe.com/xmp/sType/Area#"
                xmp:Rating="3">
              <dc:subject><rdf:Bag><rdf:li>Harbor</rdf:li></rdf:Bag></dc:subject>
              <mwg-rs:Regions rdf:parseType="Resource">
                <mwg-rs:RegionList>
                  <rdf:Bag>
                    <rdf:li rdf:parseType="Resource">
                      <mwg-rs:Type>Face</mwg-rs:Type>
                      <mwg-rs:Name>Ada Lovelace</mwg-rs:Name>
                      <mwg-rs:Area stArea:x="0.5" stArea:y="0.5" stArea:w="0.2" stArea:h="0.2" stArea:unit="normalized"/>
                    </rdf:li>
                  </rdf:Bag>
                </mwg-rs:RegionList>
              </mwg-rs:Regions>
            </rdf:Description>
          </rdf:RDF>
        </x:xmpmeta>
        """;

    /// <summary>photo.jpg with a location, photo.cr3, and the RAW's photo.xmp with a rating and a location.</summary>
    private static (string Jpeg, string Raw, string Shared) RawPlusJpeg(TestDirectory temp)
    {
        var jpeg = GpsJpeg(temp.Path);
        var raw = temp.WriteFile("photo.cr3", "raw");
        var shared = temp.WriteFile("photo.xmp",
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
            "<rdf:Description rdf:about=\"\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmp:Rating=\"2\" /></rdf:RDF></x:xmpmeta>");
        JpegMetadataRewriteTests.Writer(temp.Path).Write(
            raw, new Dictionary<MetadataField, string> { [MetadataField.Location] = "45.4375, 12.3358" }, "Details", "setup");
        Assert.True(MetadataWriteService.Read(raw).ContainsKey(MetadataField.Location));
        return (jpeg, raw, shared);
    }

    private static string GpsJpeg(string folder)
    {
        var path = Path.Combine(folder, "photo.jpg");
        using var image = new MagickImage(MagickColors.SteelBlue, 64, 48) { Format = MagickFormat.Jpeg };
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.GPSLatitude, [new Rational(27, 1), new Rational(5, 1), new Rational(59, 1)]);
        exif.SetValue(ExifTag.GPSLatitudeRef, "N");
        exif.SetValue(ExifTag.GPSLongitude, [new Rational(82, 1), new Rational(27, 1), new Rational(15, 1)]);
        exif.SetValue(ExifTag.GPSLongitudeRef, "W");
        image.SetProfile(exif);
        image.Write(path);
        return path;
    }
}
