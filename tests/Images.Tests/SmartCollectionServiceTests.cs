using System.IO;
using ImageMagick;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

public sealed class SmartCollectionServiceTests
{
    [Fact]
    public void Add_CreatesAndPersists()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "collections.json");
        var service = new SmartCollectionService(path);

        var added = service.Add("Landscape Photos", new SmartCollectionCriteria(
            Orientation: "landscape",
            MinRating: 3));

        Assert.True(added);
        Assert.Single(service.Collections);
        Assert.Equal("Landscape Photos", service.Collections[0].Name);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Add_RejectsDuplicateName()
    {
        using var temp = TestDirectory.Create();
        var service = new SmartCollectionService(Path.Combine(temp.Path, "c.json"));
        service.Add("Test", new SmartCollectionCriteria());
        Assert.False(service.Add("test", new SmartCollectionCriteria()));
    }

    [Fact]
    public void Remove_DeletesCollection()
    {
        using var temp = TestDirectory.Create();
        var service = new SmartCollectionService(Path.Combine(temp.Path, "c.json"));
        service.Add("Remove Me", new SmartCollectionCriteria());

        Assert.True(service.Remove("remove me"));
        Assert.Empty(service.Collections);
    }

    [Fact]
    public void Rename_UpdatesName()
    {
        using var temp = TestDirectory.Create();
        var service = new SmartCollectionService(Path.Combine(temp.Path, "c.json"));
        service.Add("Old", new SmartCollectionCriteria());

        Assert.True(service.Rename("Old", "New"));
        Assert.Equal("New", service.Collections[0].Name);
    }

    [Fact]
    public void MoveUp_ReordersCollections()
    {
        using var temp = TestDirectory.Create();
        var service = new SmartCollectionService(Path.Combine(temp.Path, "c.json"));
        service.Add("A", new SmartCollectionCriteria());
        service.Add("B", new SmartCollectionCriteria());

        service.MoveUp(1);

        Assert.Equal("B", service.Collections[0].Name);
        Assert.Equal("A", service.Collections[1].Name);
    }

    [Fact]
    public void Apply_FiltersByCriteria()
    {
        using var temp = TestDirectory.Create();
        var service = new SmartCollectionService(Path.Combine(temp.Path, "c.json"));
        service.Add("Rated", new SmartCollectionCriteria(MinRating: 4));

        var items = new[]
        {
            CreateItem("a.jpg", rating: 5),
            CreateItem("b.jpg", rating: 2),
            CreateItem("c.jpg", rating: 4),
        };

        var result = service.Apply("Rated", items);

        Assert.Equal(2, result.Count);
        Assert.All(result, item => Assert.True(item.Rating >= 4));
    }

    [Fact]
    public void Criteria_MatchesOrientation()
    {
        var criteria = new SmartCollectionCriteria(Orientation: "landscape");
        Assert.True(criteria.Matches(CreateItem("wide.jpg", orientation: "landscape")));
        Assert.False(criteria.Matches(CreateItem("tall.jpg", orientation: "portrait")));
    }

    [Fact]
    public void Criteria_MatchesTags()
    {
        var criteria = new SmartCollectionCriteria(RequiredTags: ["vacation"]);
        Assert.True(criteria.Matches(CreateItem("beach.jpg", tags: ["vacation", "beach"])));
        Assert.False(criteria.Matches(CreateItem("work.jpg", tags: ["office"])));
    }

    [Fact]
    public void Criteria_MatchesDuplicatesOnly()
    {
        var criteria = new SmartCollectionCriteria(DuplicatesOnly: true);
        Assert.True(criteria.Matches(CreateItem("dup.jpg", isDuplicate: true)));
        Assert.False(criteria.Matches(CreateItem("unique.jpg", isDuplicate: false)));
    }

    [Fact]
    public void Load_RestoresPersistedCollections()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "c.json");
        var service1 = new SmartCollectionService(path);
        service1.Add("Persisted", new SmartCollectionCriteria(MinRating: 3));

        var service2 = new SmartCollectionService(path);
        Assert.Single(service2.Collections);
        Assert.Equal("Persisted", service2.Collections[0].Name);
        Assert.Equal(3, service2.Collections[0].Criteria.MinRating);
    }

    [Fact]
    public void Load_WhenStoreExceedsStateLimit_DegradesToEmptyCollection()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "collections.json");
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            stream.SetLength(BoundedTextFileReader.MaxServiceStateBytes + 1L);

        var service = new SmartCollectionService(path);

        Assert.Empty(service.Collections);
    }

    [Fact]
    public void Add_UsesGuidTempFileAndLeavesFixedTempUntouched()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "c.json");
        var fixedTemp = path + ".tmp";
        File.WriteAllText(fixedTemp, "sentinel");
        var service = new SmartCollectionService(path);

        Assert.True(service.Add("Persisted", new SmartCollectionCriteria(MinRating: 3)));

        Assert.Equal("sentinel", File.ReadAllText(fixedTemp));
        Assert.Empty(Directory.EnumerateFiles(temp.Path, "c.json.*.tmp"));
    }

    [Fact]
    public void Criteria_MatchCameraLensIsoMapAreaLabelAndFaceCount()
    {
        var canon = CreateItem("canon.jpg") with
        {
            CameraMake = "Canon", CameraModel = "EOS R5", LensModel = "RF85mm F1.2 L USM", Iso = 3200,
            Latitude = 51.5, Longitude = -0.12, ColorLabel = "Red", FaceCount = 2
        };
        var fuji = CreateItem("fuji.jpg") with
        {
            CameraMake = "FUJIFILM", CameraModel = "X-T5", LensModel = "XF35mmF1.4 R", Iso = 200,
            Latitude = 48.85, Longitude = 2.35, ColorLabel = "Green", FaceCount = 0
        };
        var bare = CreateItem("bare.jpg");
        AssetSmartFilterItem[] items = [canon, fuji, bare];

        string[] Run(SmartCollectionCriteria criteria) => items.Where(criteria.Matches).Select(item => item.FileName).ToArray();

        Assert.Equal(["canon.jpg"], Run(new(Camera: "eos r5")));
        Assert.Equal(["fuji.jpg"], Run(new(Camera: "fujifilm x-t5")));
        Assert.Equal(["canon.jpg"], Run(new(Lens: "85mm")));
        Assert.Equal(["canon.jpg"], Run(new(MinIso: 3200)));
        Assert.Equal(["fuji.jpg"], Run(new(MaxIso: 400)));
        Assert.Equal(["canon.jpg"], Run(new(MapArea: new SmartCollectionMapArea(51.2, -0.6, 51.7, 0.3))));
        Assert.Equal(["canon.jpg"], Run(new(ColorLabel: "red")));
        Assert.Equal(["canon.jpg"], Run(new(MinFaces: 1)));
        Assert.Equal(["fuji.jpg", "bare.jpg"], Run(new(MaxFaces: 0)));
        Assert.Equal(["canon.jpg"], Run(new(Lens: "85", MinIso: 1600, MapArea: new SmartCollectionMapArea(50, -1, 52, 1), MinFaces: 2, MaxFaces: 2)));
    }

    [Fact]
    public void MapArea_CanCrossTheDateLine()
    {
        var area = new SmartCollectionMapArea(-20, 170, -10, -170);
        var fiji = CreateItem("fiji.jpg") with { Latitude = -17.7, Longitude = 178.0 };
        var samoa = CreateItem("samoa.jpg") with { Latitude = -13.8, Longitude = -171.8 };
        var sydney = CreateItem("sydney.jpg") with { Latitude = -33.9, Longitude = 151.2 };
        var cairns = CreateItem("cairns.jpg") with { Latitude = -16.9, Longitude = 145.8 };

        Assert.Equal(
            ["fiji.jpg", "samoa.jpg"],
            new[] { fiji, samoa, sydney, cairns }.Where(new SmartCollectionCriteria(MapArea: area).Matches).Select(item => item.FileName));
    }

    [Fact]
    public void Criteria_SummaryNamesEveryNewRule()
    {
        var summary = new SmartCollectionCriteria(
            Camera: "X-T5", Lens: "35mm", MinIso: 100, MaxIso: 800,
            MapArea: new SmartCollectionMapArea(1, 2, 3, 4), ColorLabel: "Blue", MinFaces: 1, MaxFaces: 3).ToSummary();

        Assert.Contains("X-T5", summary, StringComparison.Ordinal);
        Assert.Contains("35mm", summary, StringComparison.Ordinal);
        Assert.Contains("ISO 100-800", summary, StringComparison.Ordinal);
        Assert.Contains("map area", summary, StringComparison.Ordinal);
        Assert.Contains("Blue", summary, StringComparison.Ordinal);
        Assert.Contains("1-3 faces", summary, StringComparison.Ordinal);
        Assert.False(new SmartCollectionCriteria(ColorLabel: "Blue").IsEmpty);
        Assert.False(new SmartCollectionCriteria(MaxFaces: 0).IsEmpty);
    }

    [Fact]
    public void ACollectionFromTheCurrentRelease_LoadsAndMatchesTheSameFiles()
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile("collections.json", """
            {
              "collections": [
                {
                  "name": "Best landscapes",
                  "criteria": {
                    "folderRoots": [ "C:\\photos" ],
                    "minRating": 3,
                    "requiredTags": [ "trip" ],
                    "orientation": "landscape",
                    "duplicatesOnly": false
                  }
                }
              ]
            }
            """);
        var match = CreateItem("match.jpg", rating: 4, tags: ["trip"]) with { CameraMake = "Canon", Iso = 6400, FaceCount = 3 };
        var lowRating = CreateItem("low.jpg", rating: 2, tags: ["trip"]);
        var portrait = CreateItem("tall.jpg", rating: 5, orientation: "portrait", tags: ["trip"]);

        var service = new SmartCollectionService(path);
        var criteria = Assert.Single(service.Collections).Criteria;

        Assert.Equal(["match.jpg"], service.Apply("Best landscapes", [match, lowRating, portrait]).Select(item => item.FileName));
        Assert.Null(criteria.Camera);
        Assert.Null(criteria.MapArea);
        Assert.Null(criteria.MinFaces);
    }

    [Fact]
    public void BuildIndex_ReadsCameraLensIsoAndGpsFromExifAndLabelAndFacesFromTheSidecar()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "shot.jpg");
        using (var image = new MagickImage(MagickColors.Gray, 16, 12) { Format = MagickFormat.Jpeg })
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Make, "Canon");
            exif.SetValue(ExifTag.Model, "EOS R5");
            exif.SetValue(ExifTag.LensModel, "RF85mm F1.2 L USM");
            exif.SetValue(ExifTag.ISOSpeedRatings, new ushort[] { 3200 });
            exif.SetValue(ExifTag.GPSLatitude, [new Rational(51, 1), new Rational(30, 1), new Rational(0, 1)]);
            exif.SetValue(ExifTag.GPSLatitudeRef, "N");
            exif.SetValue(ExifTag.GPSLongitude, [new Rational(0, 1), new Rational(6, 1), new Rational(0, 1)]);
            exif.SetValue(ExifTag.GPSLongitudeRef, "W");
            image.SetProfile(exif);
            image.Write(path);
        }

        File.WriteAllText(path + ".xmp", """
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description rdf:about="" xmlns:xmp="http://ns.adobe.com/xap/1.0/"
                    xmlns:mwg-rs="http://www.metadataworkinggroup.com/schemas/regions/" xmp:Label="red">
                  <mwg-rs:Regions rdf:parseType="Resource">
                    <mwg-rs:RegionList>
                      <rdf:Bag>
                        <rdf:li rdf:parseType="Resource"><mwg-rs:Name>Ann</mwg-rs:Name><mwg-rs:Type>Face</mwg-rs:Type></rdf:li>
                        <rdf:li mwg-rs:Type="Face" />
                        <rdf:li rdf:parseType="Resource"><mwg-rs:Type>Pet</mwg-rs:Type></rdf:li>
                      </rdf:Bag>
                    </mwg-rs:RegionList>
                  </mwg-rs:Regions>
                </rdf:Description>
              </rdf:RDF>
            </x:xmpmeta>
            """);

        var item = Assert.Single(AssetSmartFilterService.BuildIndex([path], readPalette: false, findDuplicates: false));

        Assert.Equal(("Canon", "EOS R5", "RF85mm F1.2 L USM", 3200), (item.CameraMake, item.CameraModel, item.LensModel, item.Iso));
        Assert.Equal(51.5, item.Latitude!.Value, 6);
        Assert.Equal(-0.1, item.Longitude!.Value, 6);
        Assert.Equal(("Red", 2), (item.ColorLabel, item.FaceCount));
    }

    [Fact]
    public void Criteria_SummaryDescribesFilters()
    {
        var criteria = new SmartCollectionCriteria(
            MinRating: 4,
            Orientation: "landscape",
            RequiredTags: ["vacation"]);
        var summary = criteria.ToSummary();

        Assert.Contains("rating", summary);
        Assert.Contains("landscape", summary);
        Assert.Contains("1 tag", summary);
    }

    private static AssetSmartFilterItem CreateItem(
        string fileName,
        int? rating = null,
        string orientation = "landscape",
        IReadOnlyList<string>? tags = null,
        bool isDuplicate = false)
    {
        return new AssetSmartFilterItem(
            Path: $@"C:\photos\{fileName}",
            FileName: fileName,
            Folder: @"C:\photos",
            Extension: Path.GetExtension(fileName).TrimStart('.').ToUpperInvariant(),
            Format: "JPG",
            Length: 1024,
            ModifiedUtc: DateTimeOffset.UtcNow,
            Width: orientation == "landscape" ? 1920 : 1080,
            Height: orientation == "landscape" ? 1080 : 1920,
            Orientation: orientation,
            DimensionBucket: "HD",
            DateBucket: "This week",
            IsDuplicate: isDuplicate,
            Rating: rating,
            Tags: tags ?? [],
            Palette: "warm");
    }

    [Fact]
    public void Update_RenamesAndReplacesTheRulesButNeverTakesAnotherName()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "c.json");
        var service = new SmartCollectionService(path);
        service.Add("Birds", new SmartCollectionCriteria());
        service.Add("Trips", new SmartCollectionCriteria());

        Assert.True(service.Update("Birds", " birds ", new SmartCollectionCriteria(MinRating: 4)));
        Assert.False(service.Update("birds", "TRIPS", new SmartCollectionCriteria()));
        Assert.False(service.Update("birds", "  ", new SmartCollectionCriteria()));
        Assert.False(service.Update("missing", "New", new SmartCollectionCriteria()));

        var reloaded = new SmartCollectionService(path).Collections;
        Assert.Equal(["birds", "Trips"], reloaded.Select(collection => collection.Name));
        Assert.Equal(4, reloaded[0].Criteria.MinRating);
    }

    [Fact]
    public void Find_SearchesTheFoldersAndEverythingBelowThem()
    {
        using var temp = TestDirectory.Create();
        var nested = Directory.CreateDirectory(Path.Combine(temp.Path, "2026", "July")).FullName;
        var wide = WriteImage(temp.Path, "wide.png", 40, 20);
        WriteImage(temp.Path, "tall.png", 20, 40);
        var nestedWide = WriteImage(nested, "wide too.png", 60, 20);
        File.WriteAllText(Path.Combine(temp.Path, "notes.txt"), "not a photo");
        var service = new SmartCollectionService(Path.Combine(temp.Path, "c.json"));
        service.Add("Wide", new SmartCollectionCriteria(Orientation: "landscape"));

        var matches = service.Find("Wide", [temp.Path, Path.Combine(temp.Path, "gone")]);

        Assert.Equal([nestedWide, wide], matches.Paths);
        Assert.Equal(3, matches.SearchedCount);
        Assert.Equal([Path.Combine(temp.Path, "gone")], matches.UnreadFolders);
        Assert.Empty(service.Find("No such collection", [temp.Path]).Paths);
    }

    [Fact]
    public void Find_BuiltInScreenshotsUsesTheCatalogAndLeavesClearedGuessesOut()
    {
        using var temp = TestDirectory.Create();
        var named = WriteImage(temp.Path, "Screenshot_20261224-101500.png", 40, 20);
        var sorted = WriteImage(temp.Path, "capture.png", 40, 20);
        var cleared = WriteImage(temp.Path, "Screenshot 2026-12-24.png", 40, 20);
        WriteImage(temp.Path, "beach.png", 40, 20);
        var service = new SmartCollectionService(Path.Combine(temp.Path, "c.json"))
        {
            ContentKindSource = () => new Dictionary<string, CatalogContentKindState>(StringComparer.OrdinalIgnoreCase)
            {
                [sorted] = new(ContentKinds.Screenshot, Cleared: false),
                [cleared] = new(null, Cleared: true),
            }
        };

        Assert.True(service.IsBuiltIn(Strings.SmartRuleKindScreenshots));
        Assert.Equal([sorted, named], service.Find(Strings.SmartRuleKindScreenshots, [temp.Path]).Paths);
    }

    [Fact]
    public void Find_ComparesFilesOnlyWhenTheRuleAsksForCopies()
    {
        using var temp = TestDirectory.Create();
        var original = WriteImage(temp.Path, "a.png", 40, 20);
        var copy = Path.Combine(temp.Path, "b.png");
        File.Copy(original, copy);
        WriteImage(temp.Path, "c.png", 20, 40);
        var service = new SmartCollectionService(Path.Combine(temp.Path, "c.json"));
        service.Add("Copies", new SmartCollectionCriteria(DuplicatesOnly: true));

        Assert.Equal([original, copy], service.Find("Copies", [temp.Path]).Paths);
    }

    [Fact]
    public void Find_StopsWhenCanceled()
    {
        using var temp = TestDirectory.Create();
        WriteImage(temp.Path, "a.png", 40, 20);
        var service = new SmartCollectionService(Path.Combine(temp.Path, "c.json"));
        service.Add("All", new SmartCollectionCriteria());
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        Assert.Throws<OperationCanceledException>(() => service.Find("All", [temp.Path], cancellationToken: canceled.Token));
    }

    [Fact]
    public void Save_KeepsAFileItCouldNotReadInsteadOfReplacingIt()
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile("c.json", "{ \"collections\": [ { \"name\": \"Years of work\", ");
        var service = new SmartCollectionService(path);
        Assert.Empty(service.Collections);

        Assert.True(service.Add("New", new SmartCollectionCriteria()));
        Assert.True(service.Add("Newer", new SmartCollectionCriteria()));

        var kept = Assert.Single(Directory.GetFiles(temp.Path, "c.json.corrupt-*"));
        Assert.Contains("Years of work", File.ReadAllText(kept), StringComparison.Ordinal);
        Assert.Equal(2, new SmartCollectionService(path).Collections.Count);
        Assert.False(service.SaveFailed);
    }

    [Fact]
    public void Save_SaysWhenTheFileCannotBeWritten()
    {
        using var temp = TestDirectory.Create();
        // A folder with the store's name can't be replaced by a file.
        var path = Directory.CreateDirectory(Path.Combine(temp.Path, "c.json")).FullName;
        var service = new SmartCollectionService(path);

        Assert.True(service.Add("New", new SmartCollectionCriteria()));

        Assert.True(service.SaveFailed);
        Assert.Single(service.Collections);
    }

    private static string WriteImage(string folder, string name, uint width, uint height)
    {
        var path = Path.Combine(folder, name);
        using var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Teal, width, height) { Format = ImageMagick.MagickFormat.Png };
        image.Write(path);
        return path;
    }
}
