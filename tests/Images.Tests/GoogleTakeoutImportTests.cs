using System.IO;
using System.Security.Cryptography;
using System.Xml.Linq;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class GoogleTakeoutImportTests
{
    // 1985-06-15 12:00 UTC: a scanned print, which an importer must not set aside as undated.
    private const long PrintTaken = 487_684_800;

    [Fact]
    public void Plan_PairsDetailsAcrossASplitExport_AndApplyWritesSidecarsWithOneUndo()
    {
        using var temp = TestDirectory.Create();
        var beach = Photo(temp, "Takeout", "Google Photos", "Trip", "beach.jpg");
        Details(temp, """{"title":"beach.jpg","description":"Beach day","photoTakenTime":{"timestamp":"1600000000"},"geoData":{"latitude":40.5,"longitude":-74.25},"people":[{"name":"Jane Doe"}]}""",
            "Takeout 2", "Google Photos", "Trip", "beach.jpg.supplemental-metadata.json");
        var print = Photo(temp, "Takeout", "Google Photos", "Photos from 1985", "print.jpg");
        Details(temp, $$$"""{"title":"print.jpg","description":"Grandma's porch","photoTakenTime":{"timestamp":"{{{PrintTaken}}}"},"geoData":{"latitude":0.0,"longitude":0.0}}""",
            "Takeout", "Google Photos", "Photos from 1985", "print.jpg.json");
        File.WriteAllText(print + ".xmp", """
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
              <rdf:Description rdf:about="" xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:description><rdf:Alt><rdf:li xml:lang="x-default">My own caption</rdf:li></rdf:Alt></dc:description>
              </rdf:Description></rdf:RDF></x:xmpmeta>
            """);
        var first = Photo(temp, "Takeout", "Google Photos", "Trip", "IMG_1.jpg");
        var second = Photo(temp, "Takeout", "Google Photos", "Trip", "IMG_1(1).jpg");
        Details(temp, """{"title":"IMG_1.jpg","description":"First copy","photoTakenTime":{"timestamp":"1600000100"}}""", "Takeout", "Google Photos", "Trip", "IMG_1.jpg.json");
        Details(temp, """{"title":"IMG_1.jpg","description":"Second copy","photoTakenTime":{"timestamp":"1600000200"}}""", "Takeout", "Google Photos", "Trip", "IMG_1.jpg(1).json");
        Details(temp, """{"title":"gone.jpg","photoTakenTime":{"timestamp":"1600000300"}}""", "Takeout", "Google Photos", "Trip", "gone.jpg.json");
        Details(temp, """{"title":"Trip","description":"An album","date":{"timestamp":"1600000000"}}""", "Takeout", "Google Photos", "Trip", "metadata.json");
        var originals = new[] { beach, print, first, second }.ToDictionary(path => path, path => SHA256.HashData(File.ReadAllBytes(path)));
        var printSidecar = File.ReadAllText(print + ".xmp");

        var plan = GoogleTakeoutImportService.Plan(temp.Path);

        Assert.Equal(5, plan.Rows.Count);
        Assert.Equal(4, plan.ReadyCount);
        Assert.Equal(beach, plan.Rows.Single(row => row.Description == "Beach day").PhotoPath);
        Assert.Equal(second, plan.Rows.Single(row => row.Description == "Second copy").PhotoPath);
        Assert.Equal(first, plan.Rows.Single(row => row.Description == "First copy").PhotoPath);
        var orphan = plan.Rows.Single(row => row.JsonPath.EndsWith("gone.jpg.json", StringComparison.Ordinal));
        Assert.Equal(TakeoutRowStatus.PhotoMissing, orphan.Status);
        var printRow = plan.Rows.Single(row => row.PhotoPath == print);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(PrintTaken), printRow.Taken);
        Assert.Null(printRow.Place);

        var service = new GoogleTakeoutImportService(
            new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery")),
            new SettingsService(Path.Combine(temp.Path, "settings.db")));
        var result = service.Apply(plan);

        Assert.Equal((4, 0), (result.Written, result.Failed));
        var beachFields = MetadataWriteService.Read(beach);
        Assert.Equal("Beach day", beachFields[MetadataField.Description]);
        Assert.Equal("40.5, -74.25", beachFields[MetadataField.Location]);
        Assert.Contains("person:Jane Doe", beachFields[MetadataField.Keywords]);
        var printFields = MetadataWriteService.Read(print);
        Assert.Equal("My own caption", printFields[MetadataField.Description]);
        Assert.True(CaptureDateText.TryParse(printFields[MetadataField.CaptureDate], out var printDate));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(PrintTaken), new DateTimeOffset(printDate.Local, printDate.Offset!.Value));

        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        var cataloged = catalog.Rebuild([Path.GetDirectoryName(print)!]).Assets.Single();
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(PrintTaken), cataloged.Exif?.CapturedUtc);

        Assert.All(originals, pair => Assert.Equal(pair.Value, SHA256.HashData(File.ReadAllBytes(pair.Key))));
        Assert.Equal((4, 0), service.Undo(Assert.IsType<string>(result.BatchId)));
        Assert.False(File.Exists(beach + ".xmp"));
        Assert.Equal(printSidecar, File.ReadAllText(print + ".xmp"));
    }

    [Fact]
    public void PreviewWindow_ListsEveryRow_AndOnlyOffersImportWhenSomethingIsReady()
    {
        WindowThread.Run(() =>
        {
            TakeoutRow ready = new("a.jpg.json", "a.jpg", DateTimeOffset.FromUnixTimeSeconds(PrintTaken), "40.5, -74.25", "Porch", ["Jane Doe"], TakeoutRowStatus.Ready);
            TakeoutRow missing = new("b.jpg.json", null, null, null, null, [], TakeoutRowStatus.PhotoMissing);

            var window = new TakeoutImportWindow(new TakeoutPlan("C:\\Takeout", [ready, missing]));
            WindowThread.Arrange(window);
            Assert.Equal(["a.jpg", "b.jpg.json"], window.Rows.Select(row => row.Photo));
            Assert.Contains("Jane Doe", window.Rows[0].Note);
            Assert.True(window.ImportButton.IsEnabled);
            window.Close();

            var empty = new TakeoutImportWindow(new TakeoutPlan("C:\\Takeout", [missing]));
            Assert.False(empty.ImportButton.IsEnabled);
            empty.Close();
        });
    }

    private static string Photo(TestDirectory temp, params string[] parts)
    {
        var path = Path.Combine([temp.Path, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var image = new MagickImage(MagickColors.Teal, 16, 12);
        image.Write(path, MagickFormat.Jpeg);
        return path;
    }

    private static void Details(TestDirectory temp, string json, params string[] parts)
    {
        var path = Path.Combine([temp.Path, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
    }
}
