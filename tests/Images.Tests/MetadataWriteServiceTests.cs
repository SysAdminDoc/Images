using System.IO;
using System.Xml.Linq;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class MetadataWriteServiceTests
{
    internal static readonly Dictionary<MetadataField, string> Everything = new()
    {
        [MetadataField.Creator] = "Ana Lima; Ben Ross",
        [MetadataField.Copyright] = "© 2026 Ana Lima",
        [MetadataField.CopyrightStatus] = MetadataFields.Copyrighted,
        [MetadataField.RightsUrl] = "https://example.org/rights",
        [MetadataField.UsageTerms] = "Editorial use only",
        [MetadataField.Credit] = "Lima Photo",
        [MetadataField.Source] = "Studio archive",
        [MetadataField.ContactEmail] = "ana@example.org",
        [MetadataField.ContactWebsite] = "https://example.org",
        [MetadataField.ContactPhone] = "+1 555 0100",
        [MetadataField.ContactAddress] = "1 Main Street",
        [MetadataField.ContactCity] = "Portland",
        [MetadataField.ContactRegion] = "Oregon",
        [MetadataField.ContactPostalCode] = "97201",
        [MetadataField.ContactCountry] = "United States"
    };

    [Fact]
    public void Apply_FiftyMixedFiles_WritesEveryField_AndOneUndoPutsThemAllBack()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var paths = MixedPhotos(photos, 50);
        var before = paths.ToDictionary(path => path, File.ReadAllBytes);
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var writer = new MetadataWriteService(recovery, JpegMetadataRewriteTests.Backup(temp.Path));

        var result = writer.Apply(paths, Everything, replaceExisting: false, "Studio");

        Assert.Empty(result.Failed);
        Assert.Equal(50, result.Changed.Count);
        foreach (var path in paths)
        {
            Assert.Equal(Everything, TemplateFieldsOf(MetadataWriteService.Read(path)));
            if (MetadataWriteService.WritesEmbedded(path))
            {
                Assert.Equal(JpegMetadataRewriteTests.PictureData(before[path]), JpegMetadataRewriteTests.PictureData(File.ReadAllBytes(path)));
                Assert.False(File.Exists(path + ".xmp"));
            }
            else
            {
                Assert.Equal(before[path], File.ReadAllBytes(path));
                Assert.Equal(Everything, XmpFieldEditor.Read(XDocument.Load(path + ".xmp")));
            }
        }

        Assert.Empty(Directory.GetFiles(photos, ".images-*"));
        Assert.Equal(50, recovery.ListRestorableBatch(result.BatchId).Count);

        Assert.Equal((50, 0), writer.Undo(result.BatchId));

        foreach (var path in paths)
        {
            Assert.Equal(before[path], File.ReadAllBytes(path));
            Assert.False(File.Exists(path + ".xmp"));
        }
    }

    [Fact]
    public void Apply_ReadOnlyTargets_AreLeftAsTheyWere_AndTheRestIsWritten()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var lockedPhoto = JpegMetadataSamples.Write(photos, "locked.jpg", 32, 32);
        var lockedRaw = Path.Combine(photos, "locked.cr2");
        File.WriteAllText(lockedRaw, "raw");
        var lockedSidecar = lockedRaw + ".xmp";
        File.WriteAllText(lockedSidecar, "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" /></rdf:RDF></x:xmpmeta>");
        var open = JpegMetadataSamples.Write(photos, "open.jpg", 32, 32);
        var lockedBytes = File.ReadAllBytes(lockedPhoto);
        var sidecarBytes = File.ReadAllBytes(lockedSidecar);
        File.SetAttributes(lockedPhoto, FileAttributes.ReadOnly);
        File.SetAttributes(lockedSidecar, FileAttributes.ReadOnly);
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var writer = new MetadataWriteService(recovery, JpegMetadataRewriteTests.Backup(temp.Path));
        try
        {
            var result = writer.Apply([lockedPhoto, lockedRaw, open], Everything, replaceExisting: false, "Studio");

            Assert.Equal([open], result.Changed);
            Assert.Equal([lockedPhoto, lockedRaw], result.Failed.Select(failure => failure.Path));
            Assert.Contains("locked.jpg", result.Failed[0].Message);
            Assert.Equal(lockedBytes, File.ReadAllBytes(lockedPhoto));
            Assert.Equal(sidecarBytes, File.ReadAllBytes(lockedSidecar));
            Assert.Empty(Directory.GetFiles(photos, ".images-*"));
            Assert.Equal(Everything, TemplateFieldsOf(MetadataWriteService.Read(open)));
            Assert.Single(recovery.ListRestorableBatch(result.BatchId));
        }
        finally
        {
            File.SetAttributes(lockedPhoto, FileAttributes.Normal);
            File.SetAttributes(lockedSidecar, FileAttributes.Normal);
        }
    }

    [Fact]
    public void Apply_KeepsValuesAFileAlreadyHas_UnlessToldToReplaceThem()
    {
        using var temp = TestDirectory.Create();
        var photo = JpegMetadataSamples.Write(temp.Path, "picture.jpg", 32, 32);
        var raw = Path.Combine(temp.Path, "photo.nef");
        File.WriteAllText(raw, "raw");
        // Lightroom writes simple values as attributes.
        File.WriteAllText(Path.Combine(temp.Path, "photo.xmp"),
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
            "<rdf:Description rdf:about=\"\" xmlns:photoshop=\"http://ns.adobe.com/photoshop/1.0/\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" photoshop:Credit=\"Old credit\" xmp:Rating=\"3\" />" +
            "</rdf:RDF></x:xmpmeta>");
        var writer = JpegMetadataRewriteTests.Writer(temp.Path);
        writer.Write(photo, new Dictionary<MetadataField, string> { [MetadataField.Credit] = "Old credit" }, "Earlier", "earlier");
        var template = new Dictionary<MetadataField, string> { [MetadataField.Credit] = "New credit", [MetadataField.Creator] = "Ana Lima" };

        writer.Apply([photo, raw], template, replaceExisting: false, "Studio");

        foreach (var path in new[] { photo, raw })
        {
            var values = MetadataWriteService.Read(path);
            Assert.Equal("Old credit", values[MetadataField.Credit]);
            Assert.Equal("Ana Lima", values[MetadataField.Creator]);
        }

        // The sidecar Lightroom reads first is the one that changed, and its rating is kept.
        Assert.False(File.Exists(raw + ".xmp"));
        Assert.Contains("xmp:Rating=\"3\"", File.ReadAllText(Path.Combine(temp.Path, "photo.xmp")));

        writer.Apply([photo, raw], template, replaceExisting: true, "Studio");

        Assert.Equal("New credit", MetadataWriteService.Read(photo)[MetadataField.Credit]);
        Assert.Equal("New credit", MetadataWriteService.Read(raw)[MetadataField.Credit]);
    }

    [Fact]
    public void Write_NewSidecar_IsRemovedByUndo_AndAnEditedOneIsPutBack()
    {
        using var temp = TestDirectory.Create();
        var fresh = Path.Combine(temp.Path, "fresh.png");
        var edited = Path.Combine(temp.Path, "edited.png");
        using (var image = new MagickImage(MagickColors.SteelBlue, 8, 8))
        {
            image.Write(fresh, MagickFormat.Png);
            image.Write(edited, MagickFormat.Png);
        }

        var sidecar = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmp:Rating=\"5\" /></rdf:RDF></x:xmpmeta>";
        File.WriteAllText(edited + ".xmp", sidecar);
        var writer = JpegMetadataRewriteTests.Writer(temp.Path);

        var result = writer.Apply([fresh, edited], Everything, replaceExisting: true, "Studio");
        Assert.True(File.Exists(fresh + ".xmp"));
        Assert.Equal("5", XDocument.Load(edited + ".xmp").Descendants().Attributes().First(attribute => attribute.Name.LocalName == "Rating").Value);

        Assert.Equal((2, 0), writer.Undo(result.BatchId));

        Assert.False(File.Exists(fresh + ".xmp"));
        Assert.Equal(sidecar, File.ReadAllText(edited + ".xmp"));
    }

    [Fact]
    public void Writes_WithKeepModifiedDateOn_LeaveEachPhotosDateAlone()
    {
        using var temp = TestDirectory.Create();
        var jpeg = JpegMetadataSamples.Write(temp.Path, "photo.jpg", 64, 48);
        var tiff = Path.Combine(temp.Path, "scan.tif");
        var png = Path.Combine(temp.Path, "drawing.png");
        using (var image = new MagickImage(MagickColors.SteelBlue, 64, 48))
        {
            image.Write(tiff, MagickFormat.Tiff);
            image.Write(png, MagickFormat.Png);
        }

        string[] photos = [jpeg, tiff, png];
        var old = new DateTime(2019, 5, 4, 3, 2, 1, DateTimeKind.Utc);
        foreach (var photo in photos)
            File.SetLastWriteTimeUtc(photo, old);
        var writer = JpegMetadataRewriteTests.Writer(temp.Path);
        var flags = new PhotoFlagService(() => null);

        ModifiedDatePolicy.TestOverride.Value = true;
        try
        {
            foreach (var photo in photos)
            {
                Assert.True(writer.Write(photo, new Dictionary<MetadataField, string> { [MetadataField.Keywords] = "harbor" }, "Keywords", "batch").Changed);
                flags.SetRating(photo, 4);
                flags.SetLabel(photo, "Red");
                var face = new FaceReviewKey(photo, 0);
                Assert.True(FaceReviewService.MergeReviewedRegions(
                    [new FaceReviewCandidate(face, new FaceDetection(10, 10, 20, 16, 0.9, []), FaceEmbeddingQuality.Accepted, null, 1)],
                    [new FaceReviewEntry(face, FaceReviewDecision.Accepted, "Ada")]).Success);
            }
        }
        finally
        {
            ModifiedDatePolicy.TestOverride.Value = null;
        }

        foreach (var photo in photos)
        {
            Assert.Equal("harbor", MetadataWriteService.Read(photo)[MetadataField.Keywords]);
            Assert.Equal(new PhotoFlags(4, "Red", PhotoPick.None), flags.Read(photo));
            Assert.Equal(old.Ticks / TimeSpan.TicksPerSecond, File.GetLastWriteTimeUtc(photo).Ticks / TimeSpan.TicksPerSecond);
        }
    }

    // The sample JPEGs also have a caption and a capture date, which templates don't write.
    private static Dictionary<MetadataField, string> TemplateFieldsOf(Dictionary<MetadataField, string> values)
        => values.Where(value => Everything.ContainsKey(value.Key)).ToDictionary(value => value.Key, value => value.Value);

    /// <summary>JPEGs with and without metadata, PNGs and RAW files, in that rotation.</summary>
    internal static List<string> MixedPhotos(string folder, int count)
    {
        var rich = File.ReadAllBytes(JpegMetadataSamples.Write(folder, "sample-rich.jpg", 48, 32));
        File.Delete(Path.Combine(folder, "sample-rich.jpg"));
        using var image = new MagickImage(MagickColors.Teal, 24, 16);
        var plain = image.ToByteArray(MagickFormat.Jpeg);
        var png = image.ToByteArray(MagickFormat.Png);
        string[] raws = [".cr2", ".nef", ".arw"];

        var paths = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var (extension, bytes) = (i % 5) switch
            {
                0 => (".jpg", rich),
                1 => (".jpeg", plain),
                2 => (".png", png),
                3 => (raws[i % raws.Length], "not a real raw file"u8.ToArray()),
                _ => (".jpg", plain)
            };
            var path = Path.Combine(folder, $"photo{i:00}{extension}");
            File.WriteAllBytes(path, bytes);
            paths.Add(path);
        }

        return paths;
    }
}
