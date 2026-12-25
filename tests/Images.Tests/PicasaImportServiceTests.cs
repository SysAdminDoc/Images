using System.IO;
using System.Xml.Linq;
using Images.Services;

namespace Images.Tests;

public sealed class PicasaImportServiceTests
{
    [Fact]
    public void ImportFolder_ConvertsRatingsAlbumsFacesAndContactNamesToXmpSidecars()
    {
        using var temp = TestDirectory.Create();
        var photo = temp.WriteFile("photo1.jpg", "original image bytes");
        var second = temp.WriteFile("photo2.png", "second image bytes");
        var ini = temp.WriteFile(".picasa.ini", """
        [photo1.jpg]
        star=yes
        albums=Trip, Family
        faces=rect64(1000200050006000),abc123;rect64(7000100090003000),missing

        [photo2.png]
        rating=3
        album=Archive
        """);
        var contacts = temp.WriteFile("contacts.xml", """
        <contacts>
          <contact id="abc123" name="Ada Lovelace" />
        </contacts>
        """);

        var result = new PicasaImportService().ImportFolder(temp.Path, contacts);
        var sidecar = XDocument.Load(photo + ".xmp");
        var imported = XmpSidecarTestReader.Read(photo);

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, result.SidecarsWritten);
        Assert.Equal(2, result.RatingsWritten);
        Assert.Equal(3, result.AlbumsWritten);
        Assert.Equal(2, result.FacesWritten);
        Assert.Equal(1, result.ContactsResolved);
        Assert.Equal("original image bytes", File.ReadAllText(photo));
        Assert.Equal("second image bytes", File.ReadAllText(second));

        Assert.Equal(5, imported.Rating);
        Assert.Contains("album:Trip", imported.FlatKeywords);
        Assert.Contains("album:Family", imported.FlatKeywords);
        Assert.Contains("person:Ada Lovelace", imported.FlatKeywords);
        Assert.Contains("Picasa|Albums|Trip", imported.HierarchicalKeywords);
        Assert.Contains("Picasa|People|Ada Lovelace", imported.HierarchicalKeywords);

        var xml = sidecar.ToString();
        Assert.Contains("mwg-rs:Regions", xml, StringComparison.Ordinal);
        Assert.Contains("Ada Lovelace", xml, StringComparison.Ordinal);
        Assert.Contains("missing", xml, StringComparison.Ordinal);
        Assert.Contains("stArea:unit=\"normalized\"", xml, StringComparison.Ordinal);
        Assert.Contains("stArea:x=\"0.187503\"", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void ImportFolder_SkipsStructuralSectionsAndResolvesAlbumNames()
    {
        using var temp = TestDirectory.Create();
        var photo = temp.WriteFile("photo.jpg", "image bytes");
        temp.WriteFile(".picasa.ini", """
        [Picasa]
        name=My Folder

        [encoding]
        1=UTF-8

        [.album:9a7c]
        name=Summer Trip
        token=9a7c

        [Contacts2]
        abc123=Ada Lovelace;;

        [photo.jpg]
        star=yes
        albums=9a7c
        """);

        var result = new PicasaImportService().ImportFolder(temp.Path);
        var imported = XmpSidecarTestReader.Read(photo);

        Assert.True(result.Success, result.Message);
        // Only the real image row is imported; structural sections are not
        // reported as missing images.
        Assert.Equal(0, result.MissingImages);
        Assert.Equal(1, result.SidecarsWritten);
        // The album ID resolves to its display name, not the raw ID.
        Assert.Contains("album:Summer Trip", imported.FlatKeywords);
        Assert.DoesNotContain(imported.FlatKeywords, k => k.Contains("9a7c", StringComparison.Ordinal));
    }

    [Fact]
    public void ImportFolder_ReimportAfterAlbumRename_PrunesStaleTagButKeepsForeignTags()
    {
        using var temp = TestDirectory.Create();
        var photo = temp.WriteFile("photo.jpg", "image bytes");
        File.WriteAllText(Path.Combine(temp.Path, ".picasa.ini"), """
        [photo.jpg]
        albums=Trip
        """);
        Assert.True(new PicasaImportService().ImportFolder(temp.Path).Success);

        // A user adds their own keyword to the sidecar, then renames the album in Picasa.
        var sidecarPath = photo + ".xmp";
        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        var document = XDocument.Load(sidecarPath);
        document.Descendants(dc + "subject").First().Descendants(rdf + "Bag").First()
            .Add(new XElement(rdf + "li", "manual:keep"));
        document.Save(sidecarPath);

        File.WriteAllText(Path.Combine(temp.Path, ".picasa.ini"), """
        [photo.jpg]
        albums=Vacation
        """);
        Assert.True(new PicasaImportService().ImportFolder(temp.Path).Success);

        var imported = XmpSidecarTestReader.Read(photo);
        Assert.Contains("album:Vacation", imported.FlatKeywords);
        Assert.DoesNotContain("album:Trip", imported.FlatKeywords);
        Assert.Contains("manual:keep", imported.FlatKeywords);
        Assert.Contains("Picasa|Albums|Vacation", imported.HierarchicalKeywords);
        Assert.DoesNotContain("Picasa|Albums|Trip", imported.HierarchicalKeywords);
    }

    [Fact]
    public void ImportFolder_MissingIni_ReturnsFailureWithoutWritingSidecar()
    {
        using var temp = TestDirectory.Create();
        var photo = temp.WriteFile("photo.jpg", "original image bytes");

        var result = new PicasaImportService().ImportFolder(temp.Path);

        Assert.False(result.Success);
        Assert.Contains(".picasa.ini", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(photo + ".xmp"));
        Assert.Equal("original image bytes", File.ReadAllText(photo));
    }

    [Fact]
    public void ImportFolder_SkipsEntriesOutsideSelectedFolder()
    {
        using var parent = TestDirectory.Create();
        var folder = Directory.CreateDirectory(Path.Combine(parent.Path, "album")).FullName;
        var outside = parent.WriteFile("outside.jpg", "outside image bytes");
        File.WriteAllText(Path.Combine(folder, ".picasa.ini"), """
        [..\outside.jpg]
        star=yes
        """);

        var result = new PicasaImportService().ImportFolder(folder);

        Assert.False(result.Success);
        Assert.Equal(1, result.MissingImages);
        Assert.False(File.Exists(outside + ".xmp"));
        Assert.Equal("outside image bytes", File.ReadAllText(outside));
    }

    [Fact]
    public void ParseIni_HandlesCommentsAndCaseInsensitiveKeys()
    {
        using var temp = TestDirectory.Create();
        var ini = temp.WriteFile(".picasa.ini", """
        # comment
        [Photo.JPG]
        Star=YES
        Albums=One|Two
        ; another comment
        faces=rect64(00000000ffffffff),face1
        """);

        var entries = PicasaImportService.ParseIni(ini);
        var faces = PicasaImportService.ReadFaces(
            entries[0].Values,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["face1"] = "Face One" });

        Assert.Single(entries);
        Assert.Equal("Photo.JPG", entries[0].FileName);
        Assert.Equal("YES", entries[0].Values["star"]);
        Assert.Single(faces);
        Assert.Equal("Face One", faces[0].Name);
        Assert.Equal(0.5, faces[0].X, precision: 3);
        Assert.Equal(1, faces[0].Width, precision: 3);
    }

    [Fact]
    public void ImportFolder_KeepsOtherProgramsFacesAndOneRating_AndUndoPutsEverySidecarBack()
    {
        using var temp = TestDirectory.Create();
        var tagged = temp.WriteFile("tagged.jpg", "image bytes");
        var fresh = temp.WriteFile("fresh.jpg", "image bytes");
        // One region in each XMP spelling, and the rating as an element.
        var before = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
            <rdf:Description rdf:about="" xmlns:xmp="http://ns.adobe.com/xap/1.0/" xmlns:mwg-rs="http://www.metadataworkinggroup.com/schemas/regions/" xmlns:stArea="http://ns.adobe.com/xmp/sType/Area#">
            <xmp:Rating>2</xmp:Rating>
            <mwg-rs:Regions rdf:parseType="Resource"><mwg-rs:RegionList><rdf:Bag>
            <rdf:li><rdf:Description mwg-rs:Name="Grace Hopper" mwg-rs:Type="Face"><mwg-rs:Area stArea:x="0.2" stArea:y="0.2" stArea:w="0.1" stArea:h="0.1" stArea:unit="normalized"/></rdf:Description></rdf:li>
            <rdf:li rdf:parseType="Resource"><mwg-rs:Name>Alan Turing</mwg-rs:Name><mwg-rs:Type>Face</mwg-rs:Type><mwg-rs:Area rdf:parseType="Resource"><stArea:x>0.8</stArea:x><stArea:y>0.8</stArea:y><stArea:w>0.1</stArea:w><stArea:h>0.1</stArea:h><stArea:unit>normalized</stArea:unit></mwg-rs:Area></rdf:li>
            </rdf:Bag></mwg-rs:RegionList></mwg-rs:Regions>
            </rdf:Description></rdf:RDF></x:xmpmeta>
            """;
        File.WriteAllText(tagged + ".xmp", before);
        temp.WriteFile(".picasa.ini", """
        [tagged.jpg]
        rating=4
        faces=rect64(1000200050006000),abc123

        [fresh.jpg]
        star=yes
        """);
        var contacts = temp.WriteFile("contacts.xml", """<contacts><contact id="abc123" name="Ada Lovelace" /></contacts>""");
        var service = new PicasaImportService(
            new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery")),
            new SettingsService(Path.Combine(temp.Path, "settings.db")));

        var result = service.ImportFolder(temp.Path, contacts);

        Assert.True(result.Success, result.Message);
        XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        XNamespace mwg = "http://www.metadataworkinggroup.com/schemas/regions/";
        XNamespace xmp = "http://ns.adobe.com/xap/1.0/";
        var document = XDocument.Load(tagged + ".xmp");
        var names = document.Descendants(mwg + "RegionList").Elements(rdf + "Bag").Elements(rdf + "li")
            .Select(item => item.Element(rdf + "Description") ?? item)
            .Select(region => region.Attribute(mwg + "Name")?.Value ?? region.Element(mwg + "Name")?.Value)
            .Order()
            .ToList();
        Assert.Equal(["Ada Lovelace", "Alan Turing", "Grace Hopper"], names);
        var ratings = document.Descendants().Attributes(xmp + "Rating").Select(rating => rating.Value)
            .Concat(document.Descendants(xmp + "Rating").Select(rating => rating.Value))
            .ToList();
        Assert.Equal(["4"], ratings);
        Assert.True(File.Exists(fresh + ".xmp"));

        Assert.Equal((2, 0), service.Undo(Assert.IsType<string>(result.BatchId)));

        Assert.Equal(before, File.ReadAllText(tagged + ".xmp"));
        Assert.False(File.Exists(fresh + ".xmp"));
    }

    [Fact]
    public void ReadFaces_AcceptsRect64WithOmittedLeadingZeros()
    {
        var faces = PicasaImportService.ReadFaces(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["faces"] = "rect64(ffffffff),face1"
            },
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["face1"] = "Face One" });

        var face = Assert.Single(faces);
        Assert.Equal("Face One", face.Name);
        Assert.Equal(0.5, face.X, precision: 3);
        Assert.Equal(0.5, face.Y, precision: 3);
        Assert.Equal(1, face.Width, precision: 3);
        Assert.Equal(1, face.Height, precision: 3);
    }
}
